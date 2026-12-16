using System.Net;
using System.Net.Http.Json;
using System.Text;
using Expedientes.Buzon;
using Expedientes.Contratos;
using Expedientes.Pruebas.Infraestructura;
using Microsoft.Extensions.Logging;

namespace Expedientes.Pruebas;

/// <summary>El buzón probado por HTTP, como lo usan los servicios.</summary>
public sealed class PruebasBuzon : IDisposable
{
    private const string Tema = "pruebas.buzon";
    private readonly CarpetaTemporal _carpeta = new();

    public void Dispose() => _carpeta.Dispose();

    [Fact]
    public async Task Un_duplicado_por_Id_se_ignora_y_devuelve_el_offset_original()
    {
        await using var buzon = await ArrancarAsync();
        var primero = NuevoSobre("a");
        var segundo = NuevoSobre("b");

        var r1 = await PublicarAsync(buzon, primero);
        var r2 = await PublicarAsync(buzon, segundo);
        using var repetida = await buzon.Cliente.PostAsJsonAsync($"temas/{Tema}/eventos", primero, OpcionesJson.Predeterminadas);
        var r3 = await repetida.Content.ReadFromJsonAsync<RespuestaPublicacion>(OpcionesJson.Predeterminadas);

        Assert.Equal(HttpStatusCode.OK, repetida.StatusCode);
        Assert.Equal(new RespuestaPublicacion(0, false), r1);
        Assert.Equal(new RespuestaPublicacion(1, false), r2);
        Assert.Equal(new RespuestaPublicacion(0, true), r3);
        Assert.Equal(2, (await LeerAsync(buzon, 0, 100)).Eventos.Count);
    }

    [Fact]
    public async Task Lee_por_offset_y_respeta_el_maximo()
    {
        await using var buzon = await ArrancarAsync();
        var sobres = Enumerable.Range(0, 5).Select(i => NuevoSobre($"e{i}")).ToList();
        foreach (var sobre in sobres)
        {
            await PublicarAsync(buzon, sobre);
        }

        var lectura = await LeerAsync(buzon, desde: 2, max: 2);

        Assert.Equal([2L, 3L], lectura.Eventos.Select(e => e.Offset));
        Assert.Equal([sobres[2].Id, sobres[3].Id], lectura.Eventos.Select(e => e.Evento.Id));
        Assert.Equal(4, lectura.Siguiente);
        Assert.Empty((await LeerAsync(buzon, desde: 5, max: 10)).Eventos);
    }

    [Fact]
    public async Task Sobrevive_a_un_reinicio_con_offsets_e_idempotencia_intactos()
    {
        var primero = NuevoSobre("antes");
        await using (var buzon = await ArrancarAsync())
        {
            await PublicarAsync(buzon, primero);
            await PublicarAsync(buzon, NuevoSobre("antes-2"));
        }

        await using var reiniciado = await ArrancarAsync();
        var lectura = await LeerAsync(reiniciado, 0, 100);
        var duplicado = await PublicarAsync(reiniciado, primero);
        var nuevo = await PublicarAsync(reiniciado, NuevoSobre("despues"));

        Assert.Equal(2, lectura.Eventos.Count);
        Assert.Equal(primero.Id, lectura.Eventos[0].Evento.Id);
        Assert.Equal(new RespuestaPublicacion(0, true), duplicado);
        Assert.Equal(new RespuestaPublicacion(2, false), nuevo);
    }

    [Fact]
    public async Task Tolera_una_ultima_linea_cortada_y_sigue_escribiendo_bien()
    {
        var bueno = NuevoSobre("entero");
        await using (var buzon = await ArrancarAsync())
        {
            await PublicarAsync(buzon, bueno);
        }

        // Simula un apagón a mitad de escritura: media línea sin salto final.
        var fichero = Path.Combine(_carpeta.Sub("buzon"), "temas", Tema + ".jsonl");
        await File.AppendAllTextAsync(fichero, "{\"offset\":1,\"evento\":{\"id\":\"", Encoding.UTF8);

        await using (var buzon = await ArrancarAsync())
        {
            Assert.Single((await LeerAsync(buzon, 0, 100)).Eventos);
            Assert.Equal(new RespuestaPublicacion(1, false), await PublicarAsync(buzon, NuevoSobre("tras-el-corte")));
        }

        // Y el fichero ha quedado sano: un tercer arranque lee los dos eventos sin quejarse.
        await using var tercero = await ArrancarAsync();
        Assert.Equal(2, (await LeerAsync(tercero, 0, 100)).Eventos.Count);
    }

    [Fact]
    public void Al_descartar_la_linea_cortada_avisa_en_el_log()
    {
        var carpeta = _carpeta.Sub("registro");
        Directory.CreateDirectory(carpeta);
        var linea = System.Text.Json.JsonSerializer.Serialize(new EventoConOffset(0, NuevoSobre("x")), OpcionesJson.Predeterminadas);
        File.WriteAllText(Path.Combine(carpeta, "tema.cortado.jsonl"), linea + "\n{\"offset\":1,\"ev");
        var registro = new RegistroDePrueba<RegistroTemas>();

        using var temas = new RegistroTemas(carpeta, registro);

        Assert.Single(temas.Leer("tema.cortado", 0, 10).Eventos);
        Assert.Contains(registro.Entradas, e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains("línea cortada", StringComparison.Ordinal));
    }

    [Fact]
    public void Una_linea_corrupta_en_medio_impide_arrancar()
    {
        var carpeta = _carpeta.Sub("corrupto");
        Directory.CreateDirectory(carpeta);
        var linea = System.Text.Json.JsonSerializer.Serialize(new EventoConOffset(1, NuevoSobre("x")), OpcionesJson.Predeterminadas);
        File.WriteAllText(Path.Combine(carpeta, "tema.roto.jsonl"), "basura\n" + linea + "\n");

        Assert.Throws<InvalidDataException>(() => new RegistroTemas(carpeta, new RegistroDePrueba<RegistroTemas>()));
    }

    [Fact]
    public async Task Un_tema_que_no_se_pudo_abrir_se_reintenta_en_la_siguiente_peticion()
    {
        var carpeta = _carpeta.Sub("reintento");
        using var temas = new RegistroTemas(carpeta, new RegistroDePrueba<RegistroTemas>());
        var ruta = Path.Combine(carpeta, "tema.reintento.jsonl");
        await File.WriteAllTextAsync(ruta, "basura\nmas basura\n");

        await Assert.ThrowsAsync<InvalidDataException>(() => temas.AnadirAsync("tema.reintento", NuevoSobre("a"), CancellationToken.None));
        File.Delete(ruta);
        var resultado = await temas.AnadirAsync("tema.reintento", NuevoSobre("b"), CancellationToken.None);

        Assert.Equal(new RespuestaPublicacion(0, false), resultado);
    }

    [Fact]
    public void Una_ultima_linea_terminada_pero_ilegible_tambien_se_descarta()
    {
        var carpeta = _carpeta.Sub("ilegible");
        Directory.CreateDirectory(carpeta);
        var linea = System.Text.Json.JsonSerializer.Serialize(new EventoConOffset(0, NuevoSobre("x")), OpcionesJson.Predeterminadas);
        File.WriteAllText(Path.Combine(carpeta, "tema.ilegible.jsonl"), linea + "\n{\"offset\":1,\"ev\n");

        using var temas = new RegistroTemas(carpeta, new RegistroDePrueba<RegistroTemas>());

        Assert.Single(temas.Leer("tema.ilegible", 0, 10).Eventos);
    }

    [Fact]
    public async Task Cincuenta_publicaciones_concurrentes_no_repiten_offsets()
    {
        await using var buzon = await ArrancarAsync();
        var sobres = Enumerable.Range(0, 50).Select(i => NuevoSobre($"c{i}")).ToList();

        var respuestas = await Task.WhenAll(sobres.Select(s => PublicarAsync(buzon, s)));

        Assert.Equal(Enumerable.Range(0, 50).Select(i => (long)i), respuestas.Select(r => r.Offset).Order());
        var lectura = await LeerAsync(buzon, 0, 100);
        Assert.Equal(50, lectura.Eventos.Select(e => e.Evento.Id).Distinct().Count());
        Assert.Equal(Enumerable.Range(0, 50).Select(i => (long)i), lectura.Eventos.Select(e => e.Offset));
    }

    [Theory]
    [InlineData("../fuera")]
    [InlineData("Mayusculas")]
    [InlineData("con espacio")]
    public async Task Rechaza_nombres_de_tema_peligrosos(string tema)
    {
        await using var buzon = await ArrancarAsync();

        using var respuesta = await buzon.Cliente.PostAsJsonAsync(
            $"temas/{Uri.EscapeDataString(tema)}/eventos", NuevoSobre("x"), OpcionesJson.Predeterminadas);

        Assert.Equal(HttpStatusCode.BadRequest, respuesta.StatusCode);
    }

    [Fact]
    public async Task Rechaza_un_sobre_sin_Id()
    {
        await using var buzon = await ArrancarAsync();

        using var respuesta = await buzon.Cliente.PostAsJsonAsync(
            $"temas/{Tema}/eventos", NuevoSobre("x") with { Id = Guid.Empty }, OpcionesJson.Predeterminadas);

        Assert.Equal(HttpStatusCode.BadRequest, respuesta.StatusCode);
    }

    [Fact]
    public async Task Expone_salud()
    {
        await using var buzon = await ArrancarAsync();

        using var respuesta = await buzon.Cliente.GetAsync("salud");

        Assert.Equal(HttpStatusCode.OK, respuesta.StatusCode);
    }

    internal static SobreEvento NuevoSobre(string nombre)
        => SobreEvento.Crear(new DocumentoRecibido(Guid.NewGuid(), nombre + ".txt", "texto de prueba"), Guid.NewGuid(), null, TimeProvider.System);

    private Task<ServidorEnPrueba> ArrancarAsync()
        => ServidorEnPrueba.ArrancarAsync(ServicioBuzon.Construir, _carpeta.Sub("buzon"));

    private static async Task<RespuestaPublicacion> PublicarAsync(ServidorEnPrueba buzon, SobreEvento sobre)
    {
        using var respuesta = await buzon.Cliente.PostAsJsonAsync($"temas/{Tema}/eventos", sobre, OpcionesJson.Predeterminadas);
        respuesta.EnsureSuccessStatusCode();
        return (await respuesta.Content.ReadFromJsonAsync<RespuestaPublicacion>(OpcionesJson.Predeterminadas))!;
    }

    private static async Task<RespuestaLectura> LeerAsync(ServidorEnPrueba buzon, long desde, int max)
        => (await buzon.Cliente.GetFromJsonAsync<RespuestaLectura>($"temas/{Tema}/eventos?desde={desde}&max={max}", OpcionesJson.Predeterminadas))!;
}
