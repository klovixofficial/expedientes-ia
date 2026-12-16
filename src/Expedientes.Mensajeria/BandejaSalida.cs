using System.Text.Json;
using System.Threading.Channels;
using Expedientes.Contratos;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Expedientes.Mensajeria;

/// <summary>Evento pendiente de publicar, con el tema de destino.</summary>
public sealed record EventoPendiente(string Tema, SobreEvento Sobre);

/// <summary>Resultado de una modificación: si hay algo que guardar y qué eventos encolar.</summary>
public sealed record Cambio(bool HayCambios, IReadOnlyList<EventoPendiente> Eventos)
{
    /// <summary>Nada que guardar: no se toca el disco.</summary>
    public static Cambio Ninguno { get; } = new(false, []);

    /// <summary>Cambia el estado, sin eventos.</summary>
    public static Cambio SoloEstado { get; } = new(true, []);

    /// <summary>Cambia el estado y encola estos eventos en la misma escritura.</summary>
    public static Cambio ConEventos(params EventoPendiente[] eventos) => new(true, eventos);
}

/// <summary>
/// Estado de un servicio y su bandeja de salida («outbox») en un único fichero.
/// </summary>
/// <remarks>
/// <para>
/// El problema que resuelve: si un servicio guarda su estado y luego publica el evento, y el
/// broker está caído (o el proceso muere entre medias), el estado dice «recibido» pero nadie
/// se entera. Aquí el cambio de estado y los eventos que provoca se escriben juntos en una sola
/// escritura atómica; un <see cref="RepetidorBandejaSalida{TEstado}"/> los publica después.
/// </para>
/// <para>
/// En producción, esto sería una tabla «outbox» en la misma transacción de la base de datos.
/// El fichero completo se reescribe en cada cambio: vale para una muestra, no para volumen.
/// </para>
/// </remarks>
public sealed class AlmacenConBandeja<TEstado> : IDisposable where TEstado : class, new()
{
    private readonly string _ruta;
    private readonly SemaphoreSlim _cerrojo = new(1, 1);
    private readonly Channel<bool> _avisos = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    // Copia-al-escribir: estas referencias se sustituyen enteras, nunca se modifican en sitio,
    // así que las lecturas no necesitan cerrojo.
    private TEstado _estado;
    private IReadOnlyList<EventoPendiente> _pendientes;

    public AlmacenConBandeja(string ruta)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruta);
        _ruta = ruta;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ruta))!);

        if (File.Exists(ruta))
        {
            var documento = JsonSerializer.Deserialize<Documento>(File.ReadAllBytes(ruta), OpcionesJson.Predeterminadas)
                ?? throw new InvalidDataException($"El fichero de estado «{ruta}» está vacío.");
            _estado = documento.Estado;
            _pendientes = documento.Pendientes;
        }
        else
        {
            _estado = new TEstado();
            _pendientes = [];
        }
    }

    /// <summary>Eventos aún no confirmados por el buzón, en orden de llegada.</summary>
    public IReadOnlyList<EventoPendiente> Pendientes => Volatile.Read(ref _pendientes);

    /// <summary>Se escribe cuando entran pendientes nuevos, para que el repetidor no espere al siguiente sondeo.</summary>
    public ChannelReader<bool> AvisosDePendientes => _avisos.Reader;

    /// <summary>Consulta el estado actual. La función no debe modificarlo.</summary>
    public TResultado Consultar<TResultado>(Func<TEstado, TResultado> consulta)
    {
        ArgumentNullException.ThrowIfNull(consulta);
        return consulta(Volatile.Read(ref _estado));
    }

    /// <summary>
    /// Aplica un cambio y encola los eventos que devuelve, todo en una escritura atómica.
    /// Si la escritura falla, no cambia nada: ni estado ni bandeja.
    /// </summary>
    /// <param name="cambio">Recibe una copia del estado para modificarla y dice si hay cambios y qué eventos publicar.</param>
    public async Task ModificarAsync(Func<TEstado, Cambio> cambio, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cambio);
        int nuevos;
        await _cerrojo.WaitAsync(ct);
        try
        {
            var copia = Clonar(_estado);
            var resultado = cambio(copia);
            if (!resultado.HayCambios)
            {
                return;
            }

            var eventos = resultado.Eventos;
            var pendientes = new List<EventoPendiente>(_pendientes.Count + eventos.Count);
            pendientes.AddRange(_pendientes);
            pendientes.AddRange(eventos);

            // Sin token: una vez decidido el cambio, se escribe entero o no se escribe.
            await EscrituraAtomica.EscribirJsonAsync(_ruta, new Documento(copia, pendientes), CancellationToken.None);
            Volatile.Write(ref _estado, copia);
            Volatile.Write(ref _pendientes, pendientes);
            nuevos = eventos.Count;
        }
        finally
        {
            _cerrojo.Release();
        }

        if (nuevos > 0)
        {
            _avisos.Writer.TryWrite(true);
        }
    }

    /// <summary>Saca de la bandeja un evento ya confirmado por el buzón.</summary>
    public async Task MarcarEnviadoAsync(Guid idEvento, CancellationToken ct)
    {
        await _cerrojo.WaitAsync(ct);
        try
        {
            var pendientes = _pendientes.Where(p => p.Sobre.Id != idEvento).ToList();
            if (pendientes.Count == _pendientes.Count)
            {
                return;
            }

            await EscrituraAtomica.EscribirJsonAsync(_ruta, new Documento(_estado, pendientes), CancellationToken.None);
            Volatile.Write(ref _pendientes, pendientes);
        }
        finally
        {
            _cerrojo.Release();
        }
    }

    public void Dispose() => _cerrojo.Dispose();

    private static TEstado Clonar(TEstado estado)
        => JsonSerializer.Deserialize<TEstado>(JsonSerializer.SerializeToUtf8Bytes(estado, OpcionesJson.Predeterminadas), OpcionesJson.Predeterminadas)
           ?? new TEstado();

    private sealed record Documento(TEstado Estado, IReadOnlyList<EventoPendiente> Pendientes);
}

/// <summary>Ajustes del repetidor de la bandeja de salida (sección <c>Repetidor</c>).</summary>
public sealed class OpcionesRepetidor
{
    public const string Seccion = "Repetidor";

    /// <summary>Cada cuánto se revisa la bandeja aunque nadie avise.</summary>
    public TimeSpan IntervaloRevision { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan EsperaBase { get; set; } = TimeSpan.FromMilliseconds(200);

    public TimeSpan EsperaMaxima { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Publica en orden los eventos de la bandeja de salida y los marca como enviados.
/// Si el buzón está caído, espera y reintenta: los eventos siguen a salvo en disco.
/// </summary>
/// <remarks>
/// Puede publicar un evento dos veces (si muere entre publicar y marcar), pero el buzón
/// es idempotente por Id, así que el duplicado no llega a los consumidores.
/// </remarks>
public sealed class RepetidorBandejaSalida<TEstado>(
    AlmacenConBandeja<TEstado> almacen,
    IPublicadorEventos publicador,
    OpcionesRepetidor opciones,
    TimeProvider reloj,
    ILogger<RepetidorBandejaSalida<TEstado>> logger) : BackgroundService
    where TEstado : class, new()
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var fallosSeguidos = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var pendiente in almacen.Pendientes)
                {
                    using var ambito = logger.BeginScope("CorrelacionId={CorrelacionId} EventoId={EventoId}",
                        pendiente.Sobre.CorrelacionId, pendiente.Sobre.Id);
                    await publicador.PublicarAsync(pendiente.Tema, pendiente.Sobre, stoppingToken);
                    await almacen.MarcarEnviadoAsync(pendiente.Sobre.Id, stoppingToken);
                    logger.LogInformation("Evento {EventoId} ({Tipo}) publicado en {Tema} desde la bandeja de salida",
                        pendiente.Sobre.Id, pendiente.Sobre.Tipo, pendiente.Tema);
                }

                fallosSeguidos = 0;
                await EsperarAvisoOIntervaloAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                fallosSeguidos++;
                var espera = EsperaReintento.Calcular(fallosSeguidos, opciones.EsperaBase, opciones.EsperaMaxima, Random.Shared.NextDouble());
                logger.LogWarning(ex, "No se pudo vaciar la bandeja de salida ({Pendientes} pendientes); se reintenta en {Espera}",
                    almacen.Pendientes.Count, espera);
                try
                {
                    await Task.Delay(espera, reloj, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task EsperarAvisoOIntervaloAsync(CancellationToken ct)
    {
        using var limite = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var aviso = almacen.AvisosDePendientes.WaitToReadAsync(limite.Token).AsTask();
        var intervalo = Task.Delay(opciones.IntervaloRevision, reloj, limite.Token);
        await Task.WhenAny(aviso, intervalo);
        await limite.CancelAsync();
        while (almacen.AvisosDePendientes.TryRead(out _))
        {
        }

        ct.ThrowIfCancellationRequested();
    }
}
