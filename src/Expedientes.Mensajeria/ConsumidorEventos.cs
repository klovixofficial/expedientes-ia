using System.Text.Json;
using Expedientes.Contratos;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Expedientes.Mensajeria;

/// <summary>Ajustes comunes de los consumidores. Se leen de la sección <c>Consumidor</c>.</summary>
public sealed class OpcionesConsumidor
{
    public const string Seccion = "Consumidor";

    /// <summary>Intentos totales antes de desviar el evento a la cola de fallidos.</summary>
    public int MaxIntentos { get; set; } = 5;

    public TimeSpan EsperaBase { get; set; } = TimeSpan.FromMilliseconds(200);

    public TimeSpan EsperaMaxima { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Pausa entre sondeos cuando el tema no tiene eventos nuevos.</summary>
    public TimeSpan IntervaloSondeo { get; set; } = TimeSpan.FromMilliseconds(500);

    public int TamanoLote { get; set; } = 50;

    public int MaxIdsRecordados { get; set; } = 10_000;

    /// <summary>
    /// Tiempo máximo que un mensaje puede ocupar la cola, sumando intentos y esperas.
    /// Debe cubrir de sobra una ejecución normal del manejador (la IA incluida).
    /// </summary>
    public TimeSpan PresupuestoPorMensaje { get; set; } = TimeSpan.FromMinutes(3);
}

/// <summary>
/// Consumidor de un tema con entrega «al menos una vez».
/// </summary>
/// <remarks>
/// Para cada evento: descarta duplicados por Id → llama al manejador con reintentos
/// (espera exponencial con azar) → si se agotan, publica en <c>&lt;tema&gt;.fallidos</c> →
/// anota el Id como procesado → y solo entonces guarda el offset. Si el proceso muere en
/// cualquier punto, el evento se vuelve a leer, nunca se pierde.
/// </remarks>
public sealed class ConsumidorEventos<T> : BackgroundService where T : IEvento
{
    private readonly string _tema;
    private readonly string _nombre;
    private readonly IManejadorEvento<T> _manejador;
    private readonly ILectorEventos _lector;
    private readonly IPublicadorEventos _publicador;
    private readonly OpcionesConsumidor _opciones;
    private readonly TimeProvider _reloj;
    private readonly ILogger _logger;
    private readonly Random _azar;
    private readonly AlmacenEstadoConsumidor _almacen;

    public ConsumidorEventos(
        string tema,
        string nombreConsumidor,
        string carpetaEstado,
        IManejadorEvento<T> manejador,
        ILectorEventos lector,
        IPublicadorEventos publicador,
        OpcionesConsumidor opciones,
        TimeProvider reloj,
        ILogger<ConsumidorEventos<T>> logger,
        Random? azar = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tema);
        ArgumentNullException.ThrowIfNull(opciones);
        ArgumentOutOfRangeException.ThrowIfLessThan(opciones.MaxIntentos, 1);
        _tema = tema;
        _nombre = nombreConsumidor;
        _manejador = manejador;
        _lector = lector;
        _publicador = publicador;
        _opciones = opciones;
        _reloj = reloj;
        _logger = logger;
        _azar = azar ?? Random.Shared;
        _almacen = new AlmacenEstadoConsumidor(carpetaEstado, nombreConsumidor, opciones.MaxIdsRecordados, logger);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Ceder enseguida para no retrasar el arranque del resto del host.
        await Task.Yield();
        var offset = await _almacen.CargarAsync(stoppingToken);
        _logger.LogInformation("Consumidor {Consumidor} escuchando {Tema} desde el offset {Offset}", _nombre, _tema, offset);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var lote = await _lector.LeerAsync(_tema, offset, _opciones.TamanoLote, stoppingToken);
                if (lote.Count == 0)
                {
                    await Task.Delay(_opciones.IntervaloSondeo, _reloj, stoppingToken);
                    continue;
                }

                foreach (var entrada in lote)
                {
                    await ProcesarAsync(entrada, stoppingToken);
                    // El offset se guarda solo cuando el evento está resuelto (procesado o desviado).
                    offset = entrada.Offset + 1;
                    await _almacen.GuardarOffsetAsync(offset, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (ColaDetenidaException)
            {
                // Ya se dejó el error en el log. Se vuelve a intentar el mismo evento con calma:
                // si el problema era pasajero, la cola sigue sola; si no, sigue detenida y avisando.
                await EsperarSinLanzarAsync(_opciones.EsperaMaxima, stoppingToken);
            }
            catch (Exception ex)
            {
                // Buzón caído, disco lleno... No se avanza el offset: se reintentará el mismo evento.
                // No se deja morir el servicio, pero tampoco se calla: queda en el log como aviso.
                // (Aquí no hay CorrelacionId: el fallo es del lote, no de un documento.)
                using var ambito = _logger.BeginScope("Consumidor={Consumidor} Tema={Tema} Offset={Offset}", _nombre, _tema, offset);
                _logger.LogWarning(ex, "Consumidor {Consumidor} no pudo avanzar en {Tema} desde el offset {Offset}; se reintenta",
                    _nombre, _tema, offset);
                await EsperarSinLanzarAsync(_opciones.IntervaloSondeo, stoppingToken);
            }
        }
    }

    private async Task ProcesarAsync(EventoConOffset entrada, CancellationToken ct)
    {
        var sobre = entrada.Evento;
        // Ámbito con plantilla: el proveedor de consola lo imprime legible y uno estructurado
        // (JSON, OpenTelemetry) recibe cada valor como propiedad aparte.
        using var ambito = _logger.BeginScope(
            "CorrelacionId={CorrelacionId} EventoId={EventoId} Tema={Tema} Offset={Offset}",
            sobre.CorrelacionId, sobre.Id, _tema, entrada.Offset);

        if (_almacen.YaProcesado(sobre.Id))
        {
            _logger.LogInformation("Evento {EventoId} ya procesado; se descarta el duplicado", sobre.Id);
            return;
        }

        if (sobre.Tipo != T.TipoEvento)
        {
            // Un tema puede llevar varios tipos (p. ej. la cola de fallidos): lo que no es para este
            // consumidor se deja pasar, pero queda constancia.
            _logger.LogInformation("Se ignora {Tipo} v{Version}: este consumidor atiende {Esperado}", sobre.Tipo, sobre.Version, T.TipoEvento);
            return;
        }

        if (sobre.Version != T.VersionEvento)
        {
            // Es nuestro tipo con una versión que no sabemos leer. Se desvía a fallidos con el sobre
            // entero (no se pierde: se puede reinyectar cuando haya un consumidor que la entienda)
            // en vez de parar la cola, que dejaría sin procesar todo lo demás por un solo productor.
            await ResolverFalloAsync(sobre,
                $"Versión no soportada: {sobre.Tipo} v{sobre.Version} (este consumidor lee v{T.VersionEvento})", 0, ct);
            await _almacen.MarcarProcesadoAsync(sobre.Id, ct);
            return;
        }

        T datos;
        try
        {
            datos = sobre.LeerDatos<T>();
        }
        catch (JsonException ex)
        {
            // Un mensaje ilegible no mejora reintentando («mensaje veneno»): directo a fallidos.
            await ResolverFalloAsync(sobre, $"Datos ilegibles: {ex.Message}", 0, ct);
            await _almacen.MarcarProcesadoAsync(sobre.Id, ct);
            return;
        }

        // Presupuesto de tiempo por mensaje: suma intentos y esperas. Un mensaje no puede tener
        // parada la cola más de esto; al agotarse, va a fallidos como cualquier otro fallo.
        using var plazo = new CancellationTokenSource(_opciones.PresupuestoPorMensaje, _reloj);
        using var presupuesto = CancellationTokenSource.CreateLinkedTokenSource(ct, plazo.Token);

        string? motivo = null;
        var intento = 1;
        for (; ; intento++)
        {
            try
            {
                await _manejador.ManejarAsync(datos, new ContextoEvento(sobre, _tema, entrada.Offset, intento), presupuesto.Token);
                motivo = null;
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (presupuesto.IsCancellationRequested)
            {
                // En fallidos debe quedar el error real, no solo «se acabó el tiempo».
                var causa = ex is CanceladoConMotivoException ? ex.Message : motivo is null ? null : $"último error: {motivo}";
                motivo = causa is null ? PresupuestoAgotado(intento) : $"{PresupuestoAgotado(intento)}; {causa}";
                _logger.LogWarning("{Motivo} en {Tipo}", motivo, sobre.Tipo);
                break;
            }
            catch (ErrorNoReintentableException ex)
            {
                motivo = ex.Message;
                _logger.LogWarning("Fallo no reintentable en {Tipo}: {Motivo}", sobre.Tipo, motivo);
                break;
            }
            catch (Exception ex)
            {
                motivo = $"{ex.GetType().Name}: {ex.Message}";
                if (intento >= _opciones.MaxIntentos)
                {
                    _logger.LogWarning(ex, "Intento {Intento} de {MaxIntentos} fallido en {Tipo}; se agotan los intentos",
                        intento, _opciones.MaxIntentos, sobre.Tipo);
                    break;
                }

                var espera = EsperaReintento.Calcular(intento, _opciones.EsperaBase, _opciones.EsperaMaxima, _azar.NextDouble());
                _logger.LogWarning("Intento {Intento} de {MaxIntentos} fallido en {Tipo} ({Motivo}); se reintenta en {Espera}",
                    intento, _opciones.MaxIntentos, sobre.Tipo, motivo, espera);
                if (!await EsperarDentroDelPresupuestoAsync(espera, presupuesto.Token, ct))
                {
                    motivo = $"{PresupuestoAgotado(intento)}; último error: {motivo}";
                    break;
                }
            }
        }
        if (motivo is not null)
        {
            await ResolverFalloAsync(sobre, motivo, intento, ct);
        }

        await _almacen.MarcarProcesadoAsync(sobre.Id, ct);
    }

    /// <summary>
    /// Qué hacer con un evento que no se pudo procesar. En un tema normal, a su cola de fallidos.
    /// En una cola de fallidos NO hay otra detrás (nada de «.fallidos.fallidos»): se deja un error
    /// en el log y la cola se detiene en ese evento hasta que alguien lo arregle.
    /// </summary>
    private Task ResolverFalloAsync(SobreEvento original, string motivo, int intentos, CancellationToken ct)
    {
        if (!Temas.EsColaDeFallidos(_tema))
        {
            return DesviarAFallidosAsync(original, motivo, intentos, ct);
        }

        _logger.LogError("Cola de fallidos {Tema} DETENIDA en el evento {EventoId} ({Tipo}): {Motivo}. Requiere intervención.",
            _tema, original.Id, original.Tipo, motivo);
        throw new ColaDetenidaException($"Cola {_tema} detenida en {original.Id}: {motivo}");
    }

    private async Task DesviarAFallidosAsync(SobreEvento original, string motivo, int intentos, CancellationToken ct)
    {
        var temaFallidos = Temas.Fallidos(_tema);
        var fallido = _manejador.CrearSobreFallido(original, motivo, intentos, _reloj);

        // Sin publicar en fallidos no se puede avanzar: se insiste hasta que el buzón responda.
        for (var intento = 1; ; intento++)
        {
            try
            {
                if (await _manejador.YaResueltoAsync(original, ct))
                {
                    _logger.LogInformation("Evento {EventoId}: su resultado ya está publicado; no se desvía a {TemaFallidos} ({Motivo})",
                        original.Id, temaFallidos, motivo);
                    return;
                }

                await _publicador.PublicarAsync(temaFallidos, fallido, ct);
                _logger.LogWarning("Evento {EventoId} desviado a {TemaFallidos} tras {Intentos} intentos: {Motivo}",
                    original.Id, temaFallidos, intentos, motivo);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var espera = EsperaReintento.Calcular(intento, _opciones.EsperaBase, _opciones.EsperaMaxima, _azar.NextDouble());
                _logger.LogError(ex, "No se pudo publicar en {TemaFallidos}; se reintenta en {Espera}", temaFallidos, espera);
                await Task.Delay(espera, _reloj, ct);
            }
        }
    }

    private string PresupuestoAgotado(int intento)
        => $"Presupuesto de {_opciones.PresupuestoPorMensaje.TotalSeconds:0.#} s agotado en el intento {intento}";

    /// <summary>Espera dentro del presupuesto; falso si el presupuesto se agota antes (la parada sí lanza).</summary>
    private async Task<bool> EsperarDentroDelPresupuestoAsync(TimeSpan espera, CancellationToken presupuesto, CancellationToken parada)
    {
        try
        {
            await Task.Delay(espera, _reloj, presupuesto);
            return true;
        }
        catch (OperationCanceledException) when (!parada.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task EsperarSinLanzarAsync(TimeSpan espera, CancellationToken ct)
    {
        try
        {
            await Task.Delay(espera, _reloj, ct);
        }
        catch (OperationCanceledException)
        {
            // Parada ordenada: el bucle principal sale en la siguiente vuelta.
        }
    }
}

/// <summary>Una cola de fallidos no pudo procesar un evento y se detiene en él.</summary>
public sealed class ColaDetenidaException : Exception
{
    public ColaDetenidaException(string mensaje) : base(mensaje)
    {
    }

    public ColaDetenidaException()
    {
    }

    public ColaDetenidaException(string mensaje, Exception interna) : base(mensaje, interna)
    {
    }
}
/// <summary>
/// Cancelación que lleva la causa real (por ejemplo, el último error de la API antes de agotarse
/// el presupuesto), para que el motivo en fallidos sirva para algo.
/// </summary>
public sealed class CanceladoConMotivoException : OperationCanceledException
{
    public CanceladoConMotivoException(string motivo, Exception? interna, CancellationToken ct) : base(motivo, interna, ct)
    {
    }

    public CanceladoConMotivoException()
    {
    }

    public CanceladoConMotivoException(string mensaje) : base(mensaje)
    {
    }

    public CanceladoConMotivoException(string mensaje, Exception interna) : base(mensaje, interna)
    {
    }
}