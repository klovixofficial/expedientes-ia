using System.Net;
using Expedientes.Buzon;
using Expedientes.Clasificador;
using Expedientes.Contratos;
using Expedientes.Ingesta;
using Expedientes.Mensajeria;
using Expedientes.Pruebas.Infraestructura;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Expedientes.Pruebas;

/// <summary>
/// Pruebas que protegen arreglos concretos: cada una se ha comprobado rompiendo a propósito
/// lo que protege y viendo que falla.
/// </summary>
public sealed class PruebasProtecciones : IDisposable
{
    private readonly CarpetaTemporal _carpeta = new();

    public void Dispose() => _carpeta.Dispose();

    // --- Revisión forzada que llega al evento ---------------------------------------------------

    [Theory]
    [InlineData("Factura ficticia de A00000000. Base imponible, IVA y total factura.", "no figura en el catálogo")]
    [InlineData("Factura ficticia de B00000000 a 12345678Z. Base imponible, IVA y total factura.", "varios clientes")]
    public async Task Un_NIF_fuera_del_catalogo_o_dos_clientes_acaban_en_revision_humana(string texto, string motivo)
    {
        var buzon = new BuzonEnMemoria();
        var manejador = new ManejadorDocumentoRecibido(
            new ClasificadorQueBuscaTodosLosNif(), buzon, buzon, Options.Create(new OpcionesClasificador()), TimeProvider.System,
            NullLogger<ManejadorDocumentoRecibido>.Instance);
        var sobre = SobreEvento.Crear(new DocumentoRecibido(Guid.NewGuid(), "f.txt", texto), Guid.NewGuid(), null, TimeProvider.System);

        await manejador.ManejarAsync(sobre.LeerDatos<DocumentoRecibido>(), new ContextoEvento(sobre, Temas.DocumentosRecibidos, 0, 1), CancellationToken.None);

        var clasificado = Assert.Single(buzon.Eventos(Temas.DocumentosClasificados)).LeerDatos<DocumentoClasificado>();
        Assert.True(clasificado.Confianza >= 0.75);
        Assert.True(clasificado.RequiereRevisionHumana);
        Assert.Contains(motivo, clasificado.MotivoRevision, StringComparison.Ordinal);
    }

    [Fact]
    public void Un_NIF_en_el_texto_que_ni_se_busca_ni_se_extrae_obliga_a_revision()
    {
        var sesion = new SesionHerramientas(new DocumentoAClasificar("f.txt", "Factura de B00000000 (ficticia).", new DateOnly(2026, 12, 16)),
            5, NullLogger.Instance);

        var resultado = sesion.Cerrar(new ResultadoClasificacion(CategoriaDocumento.Factura, 0.95, CamposExtraidos.Vacios, "m"));

        Assert.Contains(resultado.MotivosRevision!, m => m.Contains("B0000**** y no se buscó", StringComparison.Ordinal));
    }

    // --- Enmascarado del texto libre del modelo --------------------------------------------------

    [Fact]
    public void El_motivo_libre_del_modelo_sale_con_los_NIF_enmascarados()
    {
        var resultado = AgenteClaude.ValidarSalida(
            """{"categoria":"Factura","confianza":0.9,"campos":{"nif":"B00000000"},"motivo":"Factura de B00000000 a x1234567l."}""");

        Assert.Equal("Factura de B0000**** a x1234****.", resultado.Motivo);
        Assert.Equal("B00000000", resultado.Campos.Nif);
    }

    [Fact]
    public void El_motivo_de_pedir_revision_sale_con_los_NIF_enmascarados()
    {
        var sesion = new SesionHerramientas(new DocumentoAClasificar("f.txt", "texto", new DateOnly(2026, 12, 16)), 5, NullLogger.Instance);

        sesion.Ejecutar(SesionHerramientas.PedirRevision, new { motivo = "El 12345678Z no cuadra." });
        var resultado = sesion.Cerrar(new ResultadoClasificacion(CategoriaDocumento.Otro, 0.5, CamposExtraidos.Vacios, "m"));

        Assert.Contains("Revisión pedida por el agente: El 12345**** no cuadra.", resultado.MotivosRevision!);
    }

    // --- Plazos con el TimeProvider inyectado ----------------------------------------------------

    [Fact]
    public async Task El_tiempo_maximo_por_llamada_usa_el_reloj_inyectado()
    {
        // Una hora de tiempo máximo que el reloj de pruebas dispara al instante: si el código usara el
        // reloj real, la llamada se quedaría colgada y la prueba vencería su plazo.
        var http = new ManejadorHttpFalso().NoResponder();
        var reloj = new RelojSinEsperas { DebeAcelerar = d => d == TimeSpan.FromHours(1) };
        var agente = new AgenteClaude(new FabricaHttpFalsa(http), "clave-falsa",
            new OpcionesClaude { TiempoMaximoPorLlamada = TimeSpan.FromHours(1), MaxReintentos = 0 }, reloj, NullLogger<AgenteClaude>.Instance);

        var tarea = agente.ClasificarAsync(new DocumentoAClasificar("a.txt", "texto", new DateOnly(2026, 12, 16)), CancellationToken.None);
        var terminada = await Task.WhenAny(tarea, Task.Delay(TimeSpan.FromSeconds(20)));

        Assert.Same(tarea, terminada);
        var error = await Assert.ThrowsAsync<ErrorClasificacionException>(() => tarea);
        Assert.Contains("sin respuesta", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task El_presupuesto_por_mensaje_usa_el_reloj_inyectado()
    {
        var buzon = new BuzonEnMemoria();
        var sobre = PruebasBuzon.NuevoSobre("colgado");
        await buzon.PublicarAsync("pruebas.reloj", sobre, CancellationToken.None);
        var reloj = new RelojSinEsperas { DebeAcelerar = d => d == TimeSpan.FromHours(1) };
        var consumidor = new ConsumidorEventos<DocumentoRecibido>("pruebas.reloj", "reloj", _carpeta.Sub("estado"), new ManejadorColgado(), buzon, buzon,
            new OpcionesConsumidor { IntervaloSondeo = TimeSpan.FromMilliseconds(20), PresupuestoPorMensaje = TimeSpan.FromHours(1) },
            reloj, NullLogger<ConsumidorEventos<DocumentoRecibido>>.Instance);

        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(() => buzon.Eventos("pruebas.reloj.fallidos").Count == 1, "agotar el presupuesto con el reloj de pruebas");
        await consumidor.StopAsync(CancellationToken.None);

        Assert.Contains("Presupuesto", buzon.Eventos("pruebas.reloj.fallidos")[0].LeerDatos<MensajeFallido>().Motivo, StringComparison.Ordinal);
    }

    // --- Error real al agotarse el presupuesto mientras se espera ---------------------------------

    [Fact]
    public async Task Si_el_presupuesto_se_agota_esperando_un_reintento_sale_el_error_real_de_Claude()
    {
        var http = new ManejadorHttpFalso { RespuestaPorDefecto = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) };
        // Las esperas entre reintentos corren en tiempo real (segundos); el «presupuesto» se agota antes.
        var reloj = new RelojSinEsperas { DebeAcelerar = _ => false };
        var agente = new AgenteClaude(new FabricaHttpFalsa(http), "clave-falsa",
            new OpcionesClaude { EsperaBase = TimeSpan.FromSeconds(10), EsperaMaxima = TimeSpan.FromSeconds(10) }, reloj, NullLogger<AgenteClaude>.Instance);
        using var presupuesto = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var error = await Assert.ThrowsAsync<CanceladoConMotivoException>(() =>
            agente.ClasificarAsync(new DocumentoAClasificar("a.txt", "texto", new DateOnly(2026, 12, 16)), presupuesto.Token));

        Assert.Contains("503", error.Message, StringComparison.Ordinal);
    }

    // --- Freno al arrancar ----------------------------------------------------------------------

    [Fact]
    public void El_clasificador_no_arranca_si_una_llamada_no_cabe_en_el_presupuesto()
    {
        var error = Assert.Throws<InvalidOperationException>(() => ServicioClasificador.Construir(
            [ServidorEnPrueba.ArgumentoSinRecarga],
            b => b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Servicio:Url"] = "http://127.0.0.1:0",
                ["Servicio:CarpetaDatos"] = _carpeta.Sub("clasificador"),
                ["ANTHROPIC_API_KEY"] = "clave-falsa-que-nunca-se-usa",
                ["Consumidor:PresupuestoPorMensaje"] = "00:00:30",
            })));

        Assert.Contains("no cabrían", error.Message, StringComparison.Ordinal);
    }

    // --- Proyección: comparación por contenido -----------------------------------------------------

    [Fact]
    public async Task La_proyeccion_no_reescribe_un_documento_si_llega_el_mismo_resultado_otra_vez()
    {
        using var almacen = new AlmacenConBandeja<EstadoIngesta>(_carpeta.Sub("estado.json"));
        var id = Guid.NewGuid();
        await almacen.ModificarAsync(e =>
        {
            e.Documentos[id] = new RegistroDocumento(id, "f.txt", "t", Guid.Empty, EstadoDocumento.Recibido, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
            return Cambio.SoloEstado;
        }, CancellationToken.None);
        var reloj = new RelojSinEsperas { Ahora = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero) };
        var proyeccion = new ProyeccionClasificados(almacen, reloj, NullLogger<ProyeccionClasificados>.Instance);
        var contexto = new ContextoEvento(PruebasBuzon.NuevoSobre("x"), Temas.DocumentosClasificados, 0, 1);
        DocumentoClasificado Evento() => new(id, CategoriaDocumento.Factura, 0.9, CamposExtraidos.Vacios, "m", false, "reglas",
            Traza: [new PasoHerramienta(1, SesionHerramientas.BuscarCliente, "{}", "{}", false)]);

        await proyeccion.ManejarAsync(Evento(), contexto, CancellationToken.None);
        reloj.Ahora = reloj.Ahora.AddHours(1);
        // Mismo contenido, otra instancia de la traza: no debe contar como cambio.
        await proyeccion.ManejarAsync(Evento(), contexto, CancellationToken.None);

        Assert.Equal(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero), almacen.Consultar(e => e.Documentos[id].ActualizadoUtc));
    }

    // --- Sin vigilantes de ficheros en las pruebas -------------------------------------------------

    [Fact]
    public async Task Los_servidores_de_prueba_no_vigilan_los_ficheros_de_configuracion()
    {
        await using var buzon = await ServidorEnPrueba.ArrancarAsync(ServicioBuzon.Construir, _carpeta.Sub("buzon"));

        var fuentesJson = ((IConfigurationRoot)buzon.App.Configuration).Providers.OfType<JsonConfigurationProvider>().ToList();

        Assert.All(fuentesJson, p => Assert.False(p.Source.ReloadOnChange));
    }

    /// <summary>Busca con la herramienta real cada NIF del texto y clasifica como factura segura.</summary>
    private sealed class ClasificadorQueBuscaTodosLosNif : IClasificadorDocumentos
    {
        public string Nombre => "busca-todos";

        public Task<ResultadoClasificacion> ClasificarAsync(DocumentoAClasificar documento, CancellationToken ct)
        {
            var sesion = new SesionHerramientas(documento, 10, NullLogger.Instance);
            foreach (var nif in documento.Texto.Split(' ', '.', ',').Where(p => Privacidad.PrimerNif(p) == p))
            {
                sesion.Ejecutar(SesionHerramientas.BuscarCliente, new { nif });
            }

            return Task.FromResult(sesion.Cerrar(new ResultadoClasificacion(CategoriaDocumento.Factura, 0.95, CamposExtraidos.Vacios, "m")));
        }
    }

    private sealed class ManejadorColgado : IManejadorEvento<DocumentoRecibido>
    {
        public Task ManejarAsync(DocumentoRecibido evento, ContextoEvento contexto, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
    }
}

public sealed class PruebasAnexoJsonl : IDisposable
{
    private readonly CarpetaTemporal _carpeta = new();

    public void Dispose() => _carpeta.Dispose();

    [Fact]
    public async Task Si_la_escritura_falla_a_mitad_se_deshace_lo_escrito()
    {
        var ruta = _carpeta.Sub("anexo.jsonl");
        await AnexoJsonl.AnadirLineaAsync(ruta, "{\"a\":1}"u8.ToArray());
        var antes = new FileInfo(ruta).Length;

        await Assert.ThrowsAsync<IOException>(() =>
            AnexoJsonl.AnadirLineaAsync(ruta, "{\"b\":\"una línea bastante larga\"}"u8.ToArray(), f => new FlujoQueFallaAMitad(f)));

        Assert.Equal(antes, new FileInfo(ruta).Length);
        Assert.Equal(["{\"a\":1}"], await File.ReadAllLinesAsync(ruta));
    }

    /// <summary>Escribe la mitad de lo que le piden en el fichero real y después lanza, como un disco lleno.</summary>
    private sealed class FlujoQueFallaAMitad(Stream interno) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => interno.Length;
        public override long Position { get => interno.Position; set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await interno.WriteAsync(buffer[..(buffer.Length / 2)], cancellationToken);
            await interno.FlushAsync(cancellationToken);
            throw new IOException("No queda espacio en el disco (simulado).");
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => interno.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
