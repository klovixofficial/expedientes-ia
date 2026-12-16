using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Expedientes.Contratos;

namespace Expedientes.Buzon;

/// <summary>
/// Conjunto de temas del buzón. Cada tema es un log de solo-añadir en un fichero JSONL:
/// una línea por evento, con su offset. Es la idea central de Kafka, reducida al mínimo.
/// </summary>
public sealed partial class RegistroTemas : IDisposable
{
    private readonly string _carpeta;
    private readonly ILogger<RegistroTemas> _logger;
    private readonly ConcurrentDictionary<string, Lazy<RegistroTema>> _temas = new(StringComparer.Ordinal);

    public RegistroTemas(string carpeta, ILogger<RegistroTemas> logger)
    {
        _carpeta = carpeta;
        _logger = logger;
        Directory.CreateDirectory(carpeta);

        // Al arrancar se reconstruye el índice de todos los temas que haya en disco.
        foreach (var fichero in Directory.EnumerateFiles(carpeta, "*.jsonl"))
        {
            var nombre = Path.GetFileNameWithoutExtension(fichero);
            if (EsNombreValido(nombre))
            {
                ObtenerOCrear(nombre);
            }
        }
    }

    /// <summary>
    /// Nombres en minúsculas, cifras, punto, guion y guion bajo. Al ser también nombre de
    /// fichero, esto impide rutas como <c>../../algo</c>.
    /// </summary>
    public static bool EsNombreValido(string tema) => NombreTemaValido().IsMatch(tema);

    /// <summary>Añade el evento al final del tema; si su Id ya existe, devuelve el offset original.</summary>
    public Task<RespuestaPublicacion> AnadirAsync(string tema, SobreEvento sobre, CancellationToken ct)
        => ObtenerOCrear(tema).AnadirAsync(sobre, ct);

    /// <summary>Lee hasta <paramref name="max"/> eventos desde <paramref name="desde"/>.</summary>
    public RespuestaLectura Leer(string tema, long desde, int max)
        => _temas.TryGetValue(tema, out var registro)
            ? registro.Value.Leer(desde, max)
            : new RespuestaLectura([], desde);

    /// <summary>Busca un evento por su Id; nulo si el tema o el evento no existen.</summary>
    public EventoConOffset? BuscarPorId(string tema, Guid id)
        => _temas.TryGetValue(tema, out var registro) ? registro.Value.BuscarPorId(id) : null;

    public void Dispose()
    {
        foreach (var registro in _temas.Values.Where(r => r.IsValueCreated))
        {
            registro.Value.Dispose();
        }
    }

    private RegistroTema ObtenerOCrear(string tema)
    {
        if (!EsNombreValido(tema))
        {
            throw new ArgumentException($"Nombre de tema no válido: «{tema}».", nameof(tema));
        }

        // Lazy garantiza que dos peticiones simultáneas no abran el mismo fichero dos veces.
        return _temas.GetOrAdd(tema, t => new Lazy<RegistroTema>(
            () => RegistroTema.Abrir(t, Path.Combine(_carpeta, t + ".jsonl"), _logger))).Value;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,99}$")]
    private static partial Regex NombreTemaValido();
}

/// <summary>Un tema: su fichero JSONL abierto para añadir y su índice en memoria.</summary>
internal sealed class RegistroTema : IDisposable
{
    private static readonly byte[] SaltoLinea = "\n"u8.ToArray();

    private readonly string _tema;
    private readonly FileStream _fichero;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _escritura = new(1, 1);
    private readonly Lock _lectura = new();

    // Solo se modifican con _escritura tomado, y además con _lectura, para leer sin esperar al disco.
    private readonly List<SobreEvento> _eventos;
    private readonly Dictionary<Guid, long> _indicePorId;

    private RegistroTema(string tema, FileStream fichero, List<SobreEvento> eventos, Dictionary<Guid, long> indice, ILogger logger)
    {
        _tema = tema;
        _fichero = fichero;
        _eventos = eventos;
        _indicePorId = indice;
        _logger = logger;
    }

    public static RegistroTema Abrir(string tema, string ruta, ILogger logger)
    {
        var eventos = new List<SobreEvento>();
        var indice = new Dictionary<Guid, long>();
        long bytesValidos = 0;

        if (File.Exists(ruta))
        {
            var contenido = File.ReadAllBytes(ruta);
            var posicion = 0;
            while (posicion < contenido.Length)
            {
                var finLinea = Array.IndexOf(contenido, (byte)'\n', posicion);
                var esUltima = finLinea < 0 || finLinea == contenido.Length - 1;
                var linea = finLinea < 0
                    ? contenido.AsSpan(posicion)
                    : contenido.AsSpan(posicion, finLinea - posicion);

                EventoConOffset? entrada = null;
                if (finLinea >= 0)
                {
                    try
                    {
                        entrada = JsonSerializer.Deserialize<EventoConOffset>(linea, OpcionesJson.Predeterminadas);
                    }
                    catch (JsonException)
                    {
                        // Se decide abajo: si es la última, línea cortada; si no, corrupción.
                    }
                }

                if (entrada is null)
                {
                    if (!esUltima)
                    {
                        // Una línea rota en medio no es un corte de escritura: es corrupción.
                        // Mejor no arrancar que servir un log con huecos.
                        throw new InvalidDataException($"Línea corrupta en «{ruta}», byte {posicion}.");
                    }

                    // Un evento solo cuenta si su línea acabó entera (con salto) en disco: si el
                    // proceso murió a mitad, quien lo publicó nunca recibió confirmación, así que
                    // descartarlo es seguro. Se trunca para que el siguiente evento no se pegue a la basura.
                    logger.LogWarning(
                        "Tema {Tema}: se descarta una última línea cortada de {Bytes} bytes (escritura interrumpida)",
                        tema, contenido.Length - posicion);
                    break;
                }

                if (entrada.Offset != eventos.Count || !indice.TryAdd(entrada.Evento.Id, entrada.Offset))
                {
                    throw new InvalidDataException($"Offset o Id inesperado en «{ruta}», byte {posicion}.");
                }

                eventos.Add(entrada.Evento);
                posicion = finLinea + 1;
                bytesValidos = posicion;
            }
        }

        var fichero = new FileStream(ruta, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        fichero.SetLength(bytesValidos);
        fichero.Seek(0, SeekOrigin.End);
        logger.LogInformation("Tema {Tema} abierto con {Eventos} eventos", tema, eventos.Count);
        return new RegistroTema(tema, fichero, eventos, indice, logger);
    }

    public async Task<RespuestaPublicacion> AnadirAsync(SobreEvento sobre, CancellationToken ct)
    {
        // Escritura serializada por tema: el offset es la posición en el log y no puede repetirse.
        await _escritura.WaitAsync(ct);
        try
        {
            if (_indicePorId.TryGetValue(sobre.Id, out var existente))
            {
                _logger.LogInformation("Tema {Tema}: evento {EventoId} duplicado; se devuelve el offset {Offset}", _tema, sobre.Id, existente);
                return new RespuestaPublicacion(existente, Duplicado: true);
            }

            long offset = _eventos.Count;
            var linea = JsonSerializer.SerializeToUtf8Bytes(new EventoConOffset(offset, sobre), OpcionesJson.Predeterminadas);
            var bytes = new byte[linea.Length + SaltoLinea.Length];
            linea.CopyTo(bytes, 0);
            SaltoLinea.CopyTo(bytes, linea.Length);

            // Sin token: una vez empezada, la escritura se termina. Flush(true) llega hasta el disco
            // antes de confirmar al cliente; esa es la promesa de durabilidad del buzón.
            var posicionAnterior = _fichero.Position;
            try
            {
                await _fichero.WriteAsync(bytes, CancellationToken.None);
                _fichero.Flush(flushToDisk: true);
            }
            catch
            {
                // Disco lleno o similar: se deshace lo escrito a medias para no dejar basura
                // en mitad del log, y el error sube al cliente, que reintentará.
                _fichero.SetLength(posicionAnterior);
                _fichero.Seek(posicionAnterior, SeekOrigin.Begin);
                throw;
            }

            lock (_lectura)
            {
                _eventos.Add(sobre);
                _indicePorId.Add(sobre.Id, offset);
            }
            return new RespuestaPublicacion(offset, Duplicado: false);
        }
        finally
        {
            _escritura.Release();
        }
    }

    public EventoConOffset? BuscarPorId(Guid id)
    {
        lock (_lectura)
        {
            return _indicePorId.TryGetValue(id, out var offset) ? new EventoConOffset(offset, _eventos[(int)offset]) : null;
        }
    }

    public RespuestaLectura Leer(long desde, int max)
    {
        lock (_lectura)
        {
            if (desde >= _eventos.Count)
            {
                return new RespuestaLectura([], desde);
            }

            var inicio = (int)desde;
            var cantidad = Math.Min(max, _eventos.Count - inicio);
            var lote = new List<EventoConOffset>(cantidad);
            for (var i = 0; i < cantidad; i++)
            {
                lote.Add(new EventoConOffset(inicio + i, _eventos[inicio + i]));
            }

            return new RespuestaLectura(lote, inicio + cantidad);
        }
    }

    public void Dispose()
    {
        _fichero.Dispose();
        _escritura.Dispose();
    }
}
