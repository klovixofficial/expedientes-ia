using System.Net;
using System.Net.Http.Json;
using Expedientes.Avisos;
using Expedientes.Buzon;
using Expedientes.Clasificador;
using Expedientes.Contratos;
using Expedientes.Ingesta;
using Microsoft.Extensions.DependencyInjection;

namespace Expedientes.Pruebas.Infraestructura;

/// <summary>
/// Los cuatro servicios y el buzón, cada uno en su Kestrel con puerto libre y su carpeta,
/// hablando entre sí por HTTP como en producción. Solo cambia el clasificador, si se pide.
/// </summary>
public sealed class SistemaEnProceso : IAsyncDisposable
{
    private readonly CarpetaTemporal _carpeta;
    private readonly List<ServidorEnPrueba> _servidores = [];

    private SistemaEnProceso(CarpetaTemporal carpeta) => _carpeta = carpeta;

    public ServidorEnPrueba Buzon { get; private set; } = null!;

    public ServidorEnPrueba Ingesta { get; private set; } = null!;

    public ServidorEnPrueba Avisos { get; private set; } = null!;

    public static async Task<SistemaEnProceso> ArrancarAsync(IClasificadorDocumentos? clasificador = null)
    {
        var sistema = new SistemaEnProceso(new CarpetaTemporal());
        try
        {
            var buzon = sistema.Buzon = await sistema.AnadirAsync(ServicioBuzon.Construir, "buzon", new Dictionary<string, string?>());
            var comunes = new Dictionary<string, string?>
            {
                ["Buzon:Url"] = buzon.Direccion.ToString(),
                ["Consumidor:IntervaloSondeo"] = "00:00:00.050",
                ["Consumidor:MaxIntentos"] = "3",
                ["Consumidor:EsperaBase"] = "00:00:00.010",
                ["Consumidor:EsperaMaxima"] = "00:00:00.050",
                ["Repetidor:IntervaloRevision"] = "00:00:00.100",
                ["Clasificador:UmbralConfianza"] = "0.75",
            };

            sistema.Ingesta = await sistema.AnadirAsync(ServicioIngesta.Construir, "ingesta", comunes);
            await sistema.AnadirAsync(ServicioClasificador.Construir, "clasificador", comunes,
                s => s.AddSingleton(clasificador ?? new ClasificadorPorReglas()));
            sistema.Avisos = await sistema.AnadirAsync(ServicioAvisos.Construir, "avisos", comunes);
            return sistema;
        }
        catch
        {
            await sistema.DisposeAsync();
            throw;
        }
    }

    /// <summary>Envía un documento y devuelve la respuesta 202 ya comprobada.</summary>
    public async Task<(RespuestaAlta Alta, Uri Ubicacion)> EnviarAsync(string nombreFichero, string texto, Guid? correlacion = null)
    {
        using var peticion = new HttpRequestMessage(HttpMethod.Post, "documentos")
        {
            Content = JsonContent.Create(new PeticionDocumento(nombreFichero, texto), options: OpcionesJson.Predeterminadas),
        };
        if (correlacion is { } c)
        {
            peticion.Headers.Add(ServicioIngesta.CabeceraCorrelacion, c.ToString());
        }

        using var respuesta = await Ingesta.Cliente.SendAsync(peticion);
        Assert.Equal(HttpStatusCode.Accepted, respuesta.StatusCode);
        var alta = (await respuesta.Content.ReadFromJsonAsync<RespuestaAlta>(OpcionesJson.Predeterminadas))!;
        return (alta, respuesta.Headers.Location!);
    }

    /// <summary>Publica directamente en el buzón, como haría otro productor.</summary>
    public async Task PublicarEnBuzonAsync(string tema, SobreEvento sobre)
    {
        using var respuesta = await Buzon.Cliente.PostAsJsonAsync($"temas/{tema}/eventos", sobre, OpcionesJson.Predeterminadas);
        respuesta.EnsureSuccessStatusCode();
    }

    public async Task<VistaDocumento> EsperarEstadoAsync(Guid id, EstadoDocumento esperado)
    {
        VistaDocumento? ultima = null;
        await Esperar.HastaQueAsync(async () =>
        {
            ultima = await Ingesta.Cliente.GetFromJsonAsync<VistaDocumento>($"documentos/{id}", OpcionesJson.Predeterminadas);
            return ultima?.Estado == esperado;
        }, $"que el documento {id} llegue a {esperado} (último estado: {ultima?.Estado})");
        return ultima!;
    }

    public async Task<Aviso> EsperarAvisoAsync(Guid documentoId)
    {
        Aviso? encontrado = null;
        await Esperar.HastaQueAsync(async () =>
        {
            var avisos = await Avisos.Cliente.GetFromJsonAsync<List<Aviso>>("avisos", OpcionesJson.Predeterminadas);
            encontrado = avisos?.FirstOrDefault(a => a.DocumentoId == documentoId);
            return encontrado is not null;
        }, $"un aviso del documento {documentoId}");
        return encontrado!;
    }

    public async ValueTask DisposeAsync()
    {
        // Al revés de como arrancaron: primero quien consume, el buzón el último.
        for (var i = _servidores.Count - 1; i >= 0; i--)
        {
            await _servidores[i].DisposeAsync();
        }

        _carpeta.Dispose();
    }

    private async Task<ServidorEnPrueba> AnadirAsync(
        Func<string[], Action<Microsoft.AspNetCore.Builder.WebApplicationBuilder>?, Microsoft.AspNetCore.Builder.WebApplication> construir,
        string nombre,
        Dictionary<string, string?> ajustes,
        Action<IServiceCollection>? servicios = null)
    {
        var servidor = await ServidorEnPrueba.ArrancarAsync(construir, _carpeta.Sub(nombre), ajustes, servicios);
        _servidores.Add(servidor);
        return servidor;
    }
}
