using System.Buffers;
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
        var perezoso = _temas.GetOrAdd(tema, t => new Lazy<RegistroTema>(
            () => RegistroTema.Abrir(t, Path.Combine(_carpeta, t + ".jsonl"), _logger)));
        try
        {
            return perezoso.Value;
        }
        catch
        {
            // Lazy guarda la excepción para siempre: se quita del diccionario para que la próxima
            // petición lo vuelva a intentar (un fichero bloqueado un instante no deja el tema muerto).
            _temas.TryRemove(new KeyValuePair<string, Lazy<RegistroTema>>(tema, perezoso));
            throw;
        }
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

    /// <summary>
    /// Abre el tema y reconstruye el índice leyendo el fichero por bloques (sin cargarlo entero).
    /// </summary>
    /// <remarks>
    /// Un evento solo cuenta si su línea acabó entera (con salto) en disco. Si el proceso murió a
    /// mitad de una escritura, quien publicó nunca recibió confirmación, así que descartar esa
    /// última línea es seguro; se trunca para que el siguiente evento no se pegue a la basura.
    /// Una línea rota seguida de otras no es un corte: es corrupción, y el tema no se abre.
    /// </remarks>
    public static RegistroTema Abrir(string tema, string ruta, ILogger logger)
    {
        var eventos = new List<SobreEvento>();
        var indice = new Dictionary<Guid, long>();
        long bytesValidos = 0;

        if (File.Exists(ruta))
        {
            using var lectura = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            var bufer = new byte[64 * 1024];
            var linea = new ArrayBufferWriter<byte>();
            long posicion = 0;
            long inicioLinea = 0;
            long? lineaRotaEn = null;
            int leidos;
            while ((leidos = lectura.Read(bufer)) > 0)
            {
                var resto = bufer.AsSpan(0, leidos);
                while (!resto.IsEmpty)
                {
                    var salto = resto.IndexOf((byte)'\n');
                    if (salto < 0)
                    {
                        linea.Write(resto);
                        posicion += resto.Length;
                        break;
                    }

                    linea.Write(resto[..salto]);
                    posicion += salto + 1;
                    resto = resto[(salto + 1)..];

                    if (lineaRotaEn is { } rota)
                    {
                        throw new InvalidDataException($"Línea corrupta en «{ruta}», byte {rota}.");
                    }

                    var entrada = Interpretar(linea.WrittenSpan);
                    if (entrada is null)
                    {
                        // Solo se tolera si resulta ser la última línea del fichero.
                        lineaRotaEn = inicioLinea;
                    }
                    else
                    {
                        if (entrada.Offset != eventos.Count || !indice.TryAdd(entrada.Evento.Id, entrada.Offset))
                        {
                            throw new InvalidDataException($"Offset o Id inesperado en «{ruta}», byte {inicioLinea}.");
                        }

                        eventos.Add(entrada.Evento);
                        bytesValidos = posicion;
                    }

                    linea.ResetWrittenCount();
                    inicioLinea = posicion;
                }
            }

            if (lineaRotaEn is { } rotaFinal && linea.WrittenCount > 0)
            {
                throw new InvalidDataException($"Línea corrupta en «{ruta}», byte {rotaFinal}.");
            }

            if (posicion > bytesValidos)
            {
                logger.LogWarning(
                    "Tema {Tema}: se descarta una última línea cortada de {Bytes} bytes (escritura interrumpida)",
                    tema, posicion - bytesValidos);
            }
        }

        var fichero = new FileStream(ruta, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        fichero.SetLength(bytesValidos);
        fichero.Seek(0, SeekOrigin.End);
        logger.LogInformation("Tema {Tema} abierto con {Eventos} eventos", tema, eventos.Count);
        return new RegistroTema(tema, fichero, eventos, indice, logger);
    }

    private static EventoConOffset? Interpretar(ReadOnlySpan<byte> linea)
    {
        try
        {
            return JsonSerializer.Deserialize<EventoConOffset>(linea, OpcionesJson.Predeterminadas);
        }
        catch (JsonException)
        {
            return null;
        }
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

            _logger.LogInformation("Tema {Tema}: evento {EventoId} ({Tipo}) añadido en el offset {Offset}", _tema, sobre.Id, sobre.Tipo, offset);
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
