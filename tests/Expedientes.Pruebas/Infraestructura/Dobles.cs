using System.Collections.Concurrent;
using System.Net;
using Expedientes.Clasificador;
using Expedientes.Contratos;
using Expedientes.Mensajeria;
using Microsoft.Extensions.Logging;

namespace Expedientes.Pruebas.Infraestructura;

/// <summary>
/// Broker en memoria. Por defecto NO deduplica: así se pueden simular redeliveries,
/// que es justo lo que el consumidor debe aguantar. Se puede «caer» a voluntad.
/// </summary>
public sealed class BuzonEnMemoria : IPublicadorEventos, ILectorEventos
{
    private readonly Lock _cerrojo = new();
    private readonly Dictionary<string, List<SobreEvento>> _temas = [];
    private int _intentosFallidos;

    public volatile bool Caido;

    /// <summary>Como el buzón real: un Id repetido no se añade.</summary>
    public bool Idempotente { get; init; }

    /// <summary>
    /// En este tema, guarda el evento (o lo reconoce como duplicado) pero «pierde» la respuesta:
    /// el publicador cree que falló SIEMPRE, también en los reintentos.
    /// </summary>
    public volatile string? PerderRespuestasEn;

    public int IntentosFallidos => Volatile.Read(ref _intentosFallidos);

    public IReadOnlyList<SobreEvento> Eventos(string tema)
    {
        lock (_cerrojo)
        {
            return _temas.TryGetValue(tema, out var lista) ? [.. lista] : [];
        }
    }

    public Task<RespuestaPublicacion> PublicarAsync(string tema, SobreEvento sobre, CancellationToken ct)
    {
        if (Caido)
        {
            Interlocked.Increment(ref _intentosFallidos);
            throw new HttpRequestException("Buzón caído (simulado).");
        }

        lock (_cerrojo)
        {
            if (!_temas.TryGetValue(tema, out var lista))
            {
                _temas[tema] = lista = [];
            }

            var existente = lista.FindIndex(s => s.Id == sobre.Id);
            var duplicado = Idempotente && existente >= 0;
            if (!duplicado)
            {
                lista.Add(sobre);
            }

            // Se pierde la respuesta después de guardar o de reconocer el duplicado: así el
            // reintento tampoco «sale bien» y el consumidor llega de verdad al desvío a fallidos.
            if (PerderRespuestasEn == tema)
            {
                throw new HttpRequestException("Se perdió la respuesta del buzón (simulado).");
            }

            return Task.FromResult(duplicado
                ? new RespuestaPublicacion(existente, Duplicado: true)
                : new RespuestaPublicacion(lista.Count - 1, Duplicado: false));
        }
    }

    public Task<bool> ExisteAsync(string tema, Guid idEvento, CancellationToken ct)
    {
        if (Caido)
        {
            throw new HttpRequestException("Buzón caído (simulado).");
        }

        lock (_cerrojo)
        {
            return Task.FromResult(_temas.TryGetValue(tema, out var lista) && lista.Exists(s => s.Id == idEvento));
        }
    }

    public Task<IReadOnlyList<EventoConOffset>> LeerAsync(string tema, long desde, int max, CancellationToken ct)
    {
        if (Caido)
        {
            throw new HttpRequestException("Buzón caído (simulado).");
        }

        lock (_cerrojo)
        {
            var lista = _temas.TryGetValue(tema, out var l) ? l : [];
            IReadOnlyList<EventoConOffset> lote = lista
                .Skip((int)desde)
                .Take(max)
                .Select((s, i) => new EventoConOffset(desde + i, s))
                .ToList();
            return Task.FromResult(lote);
        }
    }
}

/// <summary>Manejador configurable que cuenta las llamadas por Id de evento.</summary>
public sealed class ManejadorDePrueba<T>(Func<T, ContextoEvento, Task>? comportamiento = null) : IManejadorEvento<T>
    where T : IEvento
{
    private readonly ConcurrentDictionary<Guid, int> _llamadas = new();

    public int Llamadas(Guid idEvento) => _llamadas.GetValueOrDefault(idEvento);

    public int Total => _llamadas.Values.Sum();

    public Task ManejarAsync(T evento, ContextoEvento contexto, CancellationToken ct)
    {
        _llamadas.AddOrUpdate(contexto.Sobre.Id, 1, (_, n) => n + 1);
        return comportamiento?.Invoke(evento, contexto) ?? Task.CompletedTask;
    }
}

/// <summary>
/// <see cref="HttpMessageHandler"/> propio: responde lo que se le programa y guarda cada
/// petición (con su cuerpo ya leído) para poder inspeccionarla después.
/// </summary>
public sealed class ManejadorHttpFalso : HttpMessageHandler
{
    private readonly ConcurrentQueue<Func<CancellationToken, Task<HttpResponseMessage>>> _respuestas = new();

    public List<PeticionCapturada> Peticiones { get; } = [];

    /// <summary>Respuesta para cuando la cola se acaba (por defecto, ninguna: la prueba falla).</summary>
    public Func<HttpResponseMessage>? RespuestaPorDefecto { get; set; }

    public ManejadorHttpFalso Responder(HttpStatusCode codigo, string cuerpo = "{}", Action<HttpResponseMessage>? ajustar = null)
    {
        _respuestas.Enqueue(_ =>
        {
            var respuesta = new HttpResponseMessage(codigo) { Content = new StringContent(cuerpo) };
            ajustar?.Invoke(respuesta);
            return Task.FromResult(respuesta);
        });
        return this;
    }

    /// <summary>Simula una API que no contesta nunca (hasta que se cancela).</summary>
    public ManejadorHttpFalso NoResponder()
    {
        _respuestas.Enqueue(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Inalcanzable");
        });
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var cuerpo = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Peticiones)
        {
            Peticiones.Add(new PeticionCapturada(
                request.Method,
                request.RequestUri!,
                request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
                cuerpo));
        }

        if (_respuestas.TryDequeue(out var siguiente))
        {
            return await siguiente(cancellationToken);
        }

        return RespuestaPorDefecto?.Invoke()
            ?? throw new InvalidOperationException("El manejador HTTP falso no tiene más respuestas programadas.");
    }
}

public sealed record PeticionCapturada(HttpMethod Metodo, Uri Uri, Dictionary<string, string> Cabeceras, string Cuerpo);

/// <summary>Fábrica que entrega clientes sobre el manejador falso.</summary>
public sealed class FabricaHttpFalsa(HttpMessageHandler manejador) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(manejador, disposeHandler: false);
}

/// <summary>
/// Reloj de pruebas: hora fija y esperas instantáneas, pero anotadas. Permite comprobar que
/// se respetó un <c>retry-after</c> de 7 s sin que la prueba tarde 7 s.
/// </summary>
public sealed class RelojSinEsperas : TimeProvider
{
    public DateTimeOffset Ahora { get; set; } = new(2026, 1, 15, 9, 30, 0, TimeSpan.Zero);

    public ConcurrentQueue<TimeSpan> EsperasPedidas { get; } = new();

    /// <summary>Plazo que NO se acelera (el tiempo máximo por llamada): ese corre en tiempo real.</summary>
    public TimeSpan? NoAcelerar { get; set; }

    /// <summary>Qué plazos se disparan al instante. Por defecto, todos menos <see cref="NoAcelerar"/>.</summary>
    public Func<TimeSpan, bool>? DebeAcelerar { get; set; }

    public override DateTimeOffset GetUtcNow() => Ahora;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime != Timeout.InfiniteTimeSpan && (DebeAcelerar?.Invoke(dueTime) ?? dueTime != NoAcelerar))
        {
            EsperasPedidas.Enqueue(dueTime);
            dueTime = TimeSpan.Zero;
        }

        return base.CreateTimer(callback, state, dueTime, period);
    }
}

/// <summary>Logger que guarda los mensajes para poder comprobar los avisos.</summary>
public sealed class RegistroDePrueba<T> : ILogger<T>
{
    public ConcurrentQueue<(LogLevel Nivel, string Mensaje)> Entradas { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Entradas.Enqueue((logLevel, formatter(state, exception)));
}

/// <summary>Clasificador que no termina nunca (hasta que se cancela): deja el documento en Recibido.</summary>
public sealed class ClasificadorBloqueado : IClasificadorDocumentos
{
    public string Nombre => "bloqueado";

    public async Task<ResultadoClasificacion> ClasificarAsync(DocumentoAClasificar documento, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("Inalcanzable");
    }
}

/// <summary>Clasificador que falla siempre, con un error reintentable (como una API caída).</summary>
public sealed class ClasificadorQueSiempreFalla : IClasificadorDocumentos
{
    private int _llamadas;

    public int Llamadas => Volatile.Read(ref _llamadas);

    public string Nombre => "siempre-falla";

    public Task<ResultadoClasificacion> ClasificarAsync(DocumentoAClasificar documento, CancellationToken ct)
    {
        Interlocked.Increment(ref _llamadas);
        throw new ErrorClasificacionException("Fallo simulado del proveedor de IA", reintentable: true);
    }
}
