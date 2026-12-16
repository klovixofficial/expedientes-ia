using Expedientes.Clasificador;
using Expedientes.Contratos;
using Expedientes.Ingesta;
using Expedientes.Mensajeria;
using Expedientes.Pruebas.Infraestructura;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Expedientes.Pruebas;

/// <summary>Clasificado y fallido que compiten por el mismo documento.</summary>
public sealed class PruebasCarreras : IDisposable
{
    private readonly CarpetaTemporal _carpeta = new();

    public void Dispose() => _carpeta.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task En_la_proyeccion_gana_la_clasificacion_llegue_en_el_orden_que_llegue(bool primeroElFallo)
    {
        using var almacen = new AlmacenConBandeja<EstadoIngesta>(_carpeta.Sub("estado.json"));
        var id = Guid.NewGuid();
        await almacen.ModificarAsync(e =>
        {
            e.Documentos[id] = new RegistroDocumento(id, "f.txt", "texto", Guid.NewGuid(), EstadoDocumento.Recibido,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
            return Cambio.SoloEstado;
        }, CancellationToken.None);

        var clasificados = new ProyeccionClasificados(almacen, TimeProvider.System, NullLogger<ProyeccionClasificados>.Instance);
        var fallidos = new ProyeccionFallidos(almacen, TimeProvider.System, NullLogger<ProyeccionFallidos>.Instance);
        var contexto = new ContextoEvento(PruebasBuzon.NuevoSobre("x"), "t", 0, 1);
        var clasificado = new DocumentoClasificado(id, CategoriaDocumento.Factura, 0.9, CamposExtraidos.Vacios, "m", false, "reglas");
        var fallo = new ClasificacionFallida(id, "se perdió la respuesta", 3, Guid.NewGuid());

        if (primeroElFallo)
        {
            await fallidos.ManejarAsync(fallo, contexto, CancellationToken.None);
            await clasificados.ManejarAsync(clasificado, contexto, CancellationToken.None);
        }
        else
        {
            await clasificados.ManejarAsync(clasificado, contexto, CancellationToken.None);
            await fallidos.ManejarAsync(fallo, contexto, CancellationToken.None);
        }

        Assert.Equal(EstadoDocumento.Clasificado, almacen.Consultar(e => e.Documentos[id].Estado));
    }

    [Fact]
    public void La_proyeccion_compara_la_traza_por_contenido_y_no_por_referencia()
    {
        var id = Guid.NewGuid();
        RegistroDocumento Registro() => new(id, "f.txt", "t", Guid.Empty, EstadoDocumento.Clasificado, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            Traza: [new PasoHerramienta(1, "buscar_cliente_por_nif", "{}", "{}", false)]);

        Assert.True(Proyecciones.MismoContenido(Registro(), Registro() with { ActualizadoUtc = DateTimeOffset.UtcNow }));
        Assert.False(Proyecciones.MismoContenido(Registro(), Registro() with { Traza = [] }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Avisos_no_avisa_del_fallo_de_un_documento_que_ya_esta_clasificado(bool yaClasificado)
    {
        var buzon = new BuzonEnMemoria { Idempotente = true };
        var idRecibido = Guid.NewGuid();
        var documentoId = Guid.NewGuid();
        if (yaClasificado)
        {
            var clasificado = SobreEvento.Crear(IdDeterminista.DelClasificado(idRecibido),
                new DocumentoClasificado(documentoId, CategoriaDocumento.Factura, 0.9, CamposExtraidos.Vacios, "m", false, "reglas"),
                Guid.NewGuid(), idRecibido, TimeProvider.System);
            await buzon.PublicarAsync(Temas.DocumentosClasificados, clasificado, CancellationToken.None);
        }

        using var registro = new Expedientes.Avisos.RegistroAvisos(
            new OpcionesServicio { CarpetaDatos = _carpeta.Ruta }, NullLogger<Expedientes.Avisos.RegistroAvisos>.Instance);
        var manejador = new Expedientes.Avisos.AvisoClasificacionFallida(registro, buzon, TimeProvider.System,
            NullLogger<Expedientes.Avisos.AvisoClasificacionFallida>.Instance);

        await manejador.ManejarAsync(new ClasificacionFallida(documentoId, "se perdió la respuesta", 3, idRecibido),
            new ContextoEvento(PruebasBuzon.NuevoSobre("f"), Temas.DocumentosRecibidosFallidos, 0, 1), CancellationToken.None);

        Assert.Equal(yaClasificado ? 0 : 1, (await registro.LeerAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Si_el_clasificado_ya_se_publico_no_se_desvia_tambien_a_fallidos()
    {
        // El buzón guarda cada publicación pero «pierde» la respuesta: el clasificador cree que
        // falló, reintenta y agota los intentos, aunque su resultado ya está en el tema.
        var buzon = new BuzonEnMemoria { Idempotente = true };
        var sobre = SobreEvento.Crear(new DocumentoRecibido(Guid.NewGuid(), "factura.txt", Ejemplos.FacturaClara),
            Guid.NewGuid(), null, TimeProvider.System);
        await buzon.PublicarAsync(Temas.DocumentosRecibidos, sobre, CancellationToken.None);
        buzon.PerderRespuestasEn = Temas.DocumentosClasificados;

        var manejador = new ManejadorDocumentoRecibido(
            new ClasificadorPorReglas(), buzon, buzon, Options.Create(new OpcionesClasificador()), TimeProvider.System,
            NullLogger<ManejadorDocumentoRecibido>.Instance);
        var registro = new RegistroDePrueba<ConsumidorEventos<DocumentoRecibido>>();
        var consumidor = new ConsumidorEventos<DocumentoRecibido>(
            Temas.DocumentosRecibidos, "carrera", _carpeta.Sub("estado"), manejador, buzon, buzon,
            new OpcionesConsumidor { MaxIntentos = 3, EsperaBase = TimeSpan.FromMilliseconds(2), EsperaMaxima = TimeSpan.FromMilliseconds(5), IntervaloSondeo = TimeSpan.FromMilliseconds(20) },
            TimeProvider.System, registro);

        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(async () =>
        {
            try
            {
                return await AlmacenEstadoConsumidor.LeerOffsetGuardadoAsync(_carpeta.Sub("estado"), "carrera", CancellationToken.None) == 1;
            }
            catch (IOException)
            {
                return false;
            }
        }, "resolver el evento");
        await consumidor.StopAsync(CancellationToken.None);

        Assert.Single(buzon.Eventos(Temas.DocumentosClasificados));
        Assert.Empty(buzon.Eventos(Temas.DocumentosRecibidosFallidos));
        // Se agotaron los intentos de verdad y la decisión la tomó YaResueltoAsync.
        Assert.Contains(registro.Entradas, e => e.Mensaje.Contains("se agotan los intentos", StringComparison.Ordinal));
        Assert.Contains(registro.Entradas, e => e.Mensaje.Contains("ya está publicado", StringComparison.Ordinal));
    }
}
