using Expedientes.Contratos;
using Expedientes.Mensajeria;
using Expedientes.Pruebas.Infraestructura;
using Microsoft.Extensions.Logging.Abstractions;

namespace Expedientes.Pruebas;

public sealed class PruebasConsumidor : IDisposable
{
    private const string Tema = "pruebas.consumidor";
    private const string Nombre = "consumidor-de-prueba";
    private readonly CarpetaTemporal _carpeta = new();
    private readonly BuzonEnMemoria _buzon = new();

    private static readonly OpcionesConsumidor Rapidas = new()
    {
        MaxIntentos = 3,
        EsperaBase = TimeSpan.FromMilliseconds(5),
        EsperaMaxima = TimeSpan.FromMilliseconds(20),
        IntervaloSondeo = TimeSpan.FromMilliseconds(20),
    };

    public void Dispose() => _carpeta.Dispose();

    [Fact]
    public async Task Una_entrega_duplicada_se_procesa_una_sola_vez()
    {
        var manejador = new ManejadorDePrueba<DocumentoRecibido>();
        var repetido = PruebasBuzon.NuevoSobre("repetido");
        var ultimo = PruebasBuzon.NuevoSobre("ultimo");
        // El broker entrega el mismo evento dos veces (algo que «al menos una vez» permite).
        await PublicarAsync(repetido, repetido, ultimo);

        var consumidor = Crear(manejador);
        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(async () => await OffsetGuardadoAsync() == 3, "dejar el offset tras los tres eventos");
        await consumidor.StopAsync(CancellationToken.None);

        Assert.Equal(1, manejador.Llamadas(repetido.Id));
        Assert.Equal(1, manejador.Llamadas(ultimo.Id));
    }

    [Fact]
    public async Task Tras_N_fallos_va_a_fallidos_con_el_motivo_y_el_offset_avanza()
    {
        var manejador = new ManejadorDePrueba<DocumentoRecibido>((evento, _) =>
            evento.NombreFichero == "veneno.txt"
                ? throw new InvalidOperationException("fallo simulado")
                : Task.CompletedTask);
        var malo = PruebasBuzon.NuevoSobre("veneno");
        var bueno = PruebasBuzon.NuevoSobre("bueno");
        await PublicarAsync(malo, bueno);

        var consumidor = Crear(manejador);
        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(async () => await OffsetGuardadoAsync() == 2, "avanzar el offset más allá del fallido");
        await consumidor.StopAsync(CancellationToken.None);

        Assert.Equal(Rapidas.MaxIntentos, manejador.Llamadas(malo.Id));
        var fallido = Assert.Single(_buzon.Eventos(Temas.Fallidos(Tema)));
        var datos = fallido.LeerDatos<MensajeFallido>();
        Assert.Equal(malo.Id, datos.Original.Id);
        Assert.Equal(Rapidas.MaxIntentos, datos.Intentos);
        Assert.Contains("fallo simulado", datos.Motivo, StringComparison.Ordinal);
        Assert.Equal(malo.CorrelacionId, fallido.CorrelacionId);
        Assert.Equal(malo.Id, fallido.CausacionId);
        Assert.Equal(1, manejador.Llamadas(bueno.Id));
    }

    [Fact]
    public async Task Al_agotar_el_presupuesto_de_tiempo_va_a_fallidos_y_la_cola_sigue()
    {
        var lento = PruebasBuzon.NuevoSobre("lento");
        var siguiente = PruebasBuzon.NuevoSobre("siguiente");
        await PublicarAsync(lento, siguiente);
        var manejador = new ManejadorQueNoTermina(lento.Id);
        var opciones = new OpcionesConsumidor
        {
            MaxIntentos = 5,
            EsperaBase = TimeSpan.FromMilliseconds(5),
            EsperaMaxima = TimeSpan.FromMilliseconds(20),
            IntervaloSondeo = TimeSpan.FromMilliseconds(20),
            PresupuestoPorMensaje = TimeSpan.FromMilliseconds(200),
        };

        var consumidor = new ConsumidorEventos<DocumentoRecibido>(Tema, Nombre, CarpetaEstado, manejador, _buzon, _buzon,
            opciones, TimeProvider.System, NullLogger<ConsumidorEventos<DocumentoRecibido>>.Instance);
        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(async () => await OffsetGuardadoAsync() == 2, "dejar atrás el mensaje lento");
        await consumidor.StopAsync(CancellationToken.None);

        var fallido = Assert.Single(_buzon.Eventos(Temas.Fallidos(Tema))).LeerDatos<MensajeFallido>();
        Assert.Equal(lento.Id, fallido.Original.Id);
        Assert.Contains("Presupuesto", fallido.Motivo, StringComparison.Ordinal);
        Assert.Contains(siguiente.Id, manejador.Atendidos);
    }

    [Fact]
    public async Task Al_agotar_el_presupuesto_queda_en_fallidos_el_error_real_del_intento_anterior()
    {
        var sobre = PruebasBuzon.NuevoSobre("primero-falla-luego-se-cuelga");
        await PublicarAsync(sobre);
        var opciones = new OpcionesConsumidor
        {
            MaxIntentos = 5,
            EsperaBase = TimeSpan.FromMilliseconds(5),
            EsperaMaxima = TimeSpan.FromMilliseconds(10),
            IntervaloSondeo = TimeSpan.FromMilliseconds(20),
            PresupuestoPorMensaje = TimeSpan.FromMilliseconds(300),
        };

        var consumidor = new ConsumidorEventos<DocumentoRecibido>(Tema, Nombre, CarpetaEstado, new ManejadorQueFallaYSeCuelga(), _buzon, _buzon,
            opciones, TimeProvider.System, NullLogger<ConsumidorEventos<DocumentoRecibido>>.Instance);
        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(async () => await OffsetGuardadoAsync() == 1, "resolver el mensaje");
        await consumidor.StopAsync(CancellationToken.None);

        var motivo = Assert.Single(_buzon.Eventos(Temas.Fallidos(Tema))).LeerDatos<MensajeFallido>().Motivo;
        Assert.Contains("Presupuesto", motivo, StringComparison.Ordinal);
        Assert.Contains("el proveedor devolvió 503", motivo, StringComparison.Ordinal);
    }

    private sealed class ManejadorQueFallaYSeCuelga : IManejadorEvento<DocumentoRecibido>
    {
        public async Task ManejarAsync(DocumentoRecibido evento, ContextoEvento contexto, CancellationToken ct)
        {
            if (contexto.Intento == 1)
            {
                throw new HttpRequestException("el proveedor devolvió 503");
            }

            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    private sealed class ManejadorQueNoTermina(Guid idLento) : IManejadorEvento<DocumentoRecibido>
    {
        public System.Collections.Concurrent.ConcurrentBag<Guid> Atendidos { get; } = [];

        public async Task ManejarAsync(DocumentoRecibido evento, ContextoEvento contexto, CancellationToken ct)
        {
            if (contexto.Sobre.Id == idLento)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            Atendidos.Add(contexto.Sobre.Id);
        }
    }

    [Fact]
    public async Task En_una_cola_de_fallidos_un_fallo_no_crea_otra_cola_detras_sino_que_la_detiene_con_error()
    {
        const string colaDeFallidos = "pruebas.consumidor.fallidos";
        var sobre = PruebasBuzon.NuevoSobre("fallo-de-un-fallo");
        await _buzon.PublicarAsync(colaDeFallidos, sobre, CancellationToken.None);
        var manejador = new ManejadorDePrueba<DocumentoRecibido>((_, _) => throw new InvalidOperationException("no se puede avisar"));
        var registro = new RegistroDePrueba<ConsumidorEventos<DocumentoRecibido>>();

        var consumidor = new ConsumidorEventos<DocumentoRecibido>(colaDeFallidos, Nombre, CarpetaEstado, manejador, _buzon, _buzon,
            Rapidas, TimeProvider.System, registro);
        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(() => registro.Entradas.Any(e => e.Nivel == Microsoft.Extensions.Logging.LogLevel.Error),
            "dejar el error de cola detenida");
        await consumidor.StopAsync(CancellationToken.None);

        Assert.Empty(_buzon.Eventos(colaDeFallidos + Temas.SufijoFallidos));
        Assert.Equal(0, await OffsetGuardadoAsync());
        Assert.Contains(registro.Entradas, e => e.Mensaje.Contains("DETENIDA", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Un_error_no_reintentable_va_a_fallidos_al_primer_intento()
    {
        var manejador = new ManejadorDePrueba<DocumentoRecibido>((_, _) => throw new ErrorNoReintentableException("petición inválida"));
        var sobre = PruebasBuzon.NuevoSobre("invalido");
        await PublicarAsync(sobre);

        var consumidor = Crear(manejador);
        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(() => _buzon.Eventos(Temas.Fallidos(Tema)).Count == 1, "desviar a fallidos");
        await consumidor.StopAsync(CancellationToken.None);

        Assert.Equal(1, manejador.Llamadas(sobre.Id));
    }

    [Fact]
    public async Task Un_nulo_donde_el_contrato_no_lo_admite_va_a_fallidos_al_primer_intento()
    {
        var manejador = new ManejadorDePrueba<DocumentoRecibido>();
        var valido = PruebasBuzon.NuevoSobre("con-nulo");
        var datos = System.Text.Json.Nodes.JsonNode.Parse(valido.Datos.GetRawText())!;
        datos["nombreFichero"] = null;
        var conNulo = valido with { Datos = System.Text.Json.JsonSerializer.SerializeToElement(datos) };
        await PublicarAsync(conNulo);

        var consumidor = Crear(manejador);
        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(async () => await OffsetGuardadoAsync() == 1, "resolver el evento con el nulo");
        await consumidor.StopAsync(CancellationToken.None);

        Assert.Equal(0, manejador.Total);
        var fallido = Assert.Single(_buzon.Eventos(Temas.Fallidos(Tema))).LeerDatos<MensajeFallido>();
        Assert.Equal(0, fallido.Intentos);
        Assert.Contains("Datos ilegibles", fallido.Motivo, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Si_muere_antes_de_guardar_el_offset_al_reanudar_no_reprocesa()
    {
        var manejador = new ManejadorDePrueba<DocumentoRecibido>();
        var primero = PruebasBuzon.NuevoSobre("primero");
        await PublicarAsync(primero);

        var antes = Crear(manejador);
        await antes.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(async () => await OffsetGuardadoAsync() == 1, "guardar el offset tras el primer evento");
        await antes.StopAsync(CancellationToken.None);

        // «Muerte» justo antes de guardar el offset: el Id ya consta como procesado, pero el
        // offset en disco sigue siendo el anterior. Es exactamente el estado que quedaría.
        await new AlmacenEstadoConsumidor(CarpetaEstado, Nombre, 100).GuardarOffsetAsync(0, CancellationToken.None);

        var segundo = PruebasBuzon.NuevoSobre("segundo");
        await PublicarAsync(segundo);
        var despues = Crear(manejador);
        await despues.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(async () => await OffsetGuardadoAsync() == 2, "procesar el segundo evento tras reanudar");
        await despues.StopAsync(CancellationToken.None);

        Assert.Equal(1, manejador.Llamadas(primero.Id));
        Assert.Equal(1, manejador.Llamadas(segundo.Id));
    }

    [Fact]
    public async Task Con_el_buzon_caido_no_avanza_y_retoma_al_volver()
    {
        var manejador = new ManejadorDePrueba<DocumentoRecibido>();
        var sobre = PruebasBuzon.NuevoSobre("espera");
        await PublicarAsync(sobre);
        _buzon.Caido = true;

        var consumidor = Crear(manejador);
        await consumidor.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.Equal(0, manejador.Total);

        _buzon.Caido = false;
        await Esperar.HastaQueAsync(() => manejador.Llamadas(sobre.Id) == 1, "procesar al volver el buzón");
        await consumidor.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Un_evento_de_otro_tipo_se_ignora_dejando_constancia_en_el_log()
    {
        var manejador = new ManejadorDePrueba<DocumentoClasificado>();
        var registro = new RegistroDePrueba<ConsumidorEventos<DocumentoClasificado>>();
        await PublicarAsync(PruebasBuzon.NuevoSobre("de-otro-tipo"));

        var consumidor = new ConsumidorEventos<DocumentoClasificado>(
            Tema, Nombre, CarpetaEstado, manejador, _buzon, _buzon, Rapidas, TimeProvider.System, registro);
        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(async () => await OffsetGuardadoAsync() == 1, "pasar por encima del evento ajeno");
        await consumidor.StopAsync(CancellationToken.None);

        Assert.Equal(0, manejador.Total);
        Assert.Empty(_buzon.Eventos(Temas.Fallidos(Tema)));
        Assert.Contains(registro.Entradas, e => e.Nivel == Microsoft.Extensions.Logging.LogLevel.Information
            && e.Mensaje.Contains("Se ignora DocumentoRecibido", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Una_version_desconocida_del_tipo_esperado_va_a_fallidos_sin_llamar_al_manejador()
    {
        var manejador = new ManejadorDePrueba<DocumentoRecibido>();
        var futura = PruebasBuzon.NuevoSobre("v2") with { Version = 2 };
        var siguiente = PruebasBuzon.NuevoSobre("v1");
        await PublicarAsync(futura, siguiente);

        var consumidor = Crear(manejador);
        await consumidor.StartAsync(CancellationToken.None);
        await Esperar.HastaQueAsync(async () => await OffsetGuardadoAsync() == 2, "pasar la versión desconocida y seguir");
        await consumidor.StopAsync(CancellationToken.None);

        Assert.Equal(0, manejador.Llamadas(futura.Id));
        Assert.Equal(1, manejador.Llamadas(siguiente.Id));
        var fallido = Assert.Single(_buzon.Eventos(Temas.Fallidos(Tema))).LeerDatos<MensajeFallido>();
        Assert.Equal((futura.Id, 2), (fallido.Original.Id, fallido.Original.Version));
        Assert.Contains("Versión no soportada", fallido.Motivo, StringComparison.Ordinal);
    }

    private string CarpetaEstado => _carpeta.Sub("estado");

    private ConsumidorEventos<DocumentoRecibido> Crear(ManejadorDePrueba<DocumentoRecibido> manejador)
        => new(Tema, Nombre, CarpetaEstado, manejador, _buzon, _buzon, Rapidas, TimeProvider.System,
            NullLogger<ConsumidorEventos<DocumentoRecibido>>.Instance, new Random(42));

    private async Task PublicarAsync(params SobreEvento[] sobres)
    {
        foreach (var sobre in sobres)
        {
            await _buzon.PublicarAsync(Tema, sobre, CancellationToken.None);
        }
    }

    /// <summary>Lee el offset persistido como lo haría un proceso nuevo; -1 si el fichero está ocupado.</summary>
    private async Task<long> OffsetGuardadoAsync()
    {
        try
        {
            return await AlmacenEstadoConsumidor.LeerOffsetGuardadoAsync(CarpetaEstado, Nombre, CancellationToken.None);
        }
        catch (IOException)
        {
            return -1;
        }
    }
}
