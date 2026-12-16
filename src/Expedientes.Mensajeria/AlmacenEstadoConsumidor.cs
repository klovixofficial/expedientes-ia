using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Expedientes.Mensajeria;

/// <summary>
/// Estado persistente de un consumidor: el offset por el que va y los Ids ya procesados.
/// </summary>
/// <remarks>
/// <para>
/// El orden es: procesar → anotar el Id → guardar el offset. Si el proceso muere entre los dos
/// últimos pasos, al volver se relee el evento, pero su Id ya consta y no se repite el efecto.
/// </para>
/// <para>
/// Ficheros:
/// <list type="bullet">
/// <item><c>.offset.json</c>: escritura atómica (temporal + renombrado).</item>
/// <item><c>.procesados.log</c>: un Id por línea, de solo añadir; coste constante por evento.
/// Una última línea cortada se recorta al abrir.</item>
/// <item><c>.procesados.json</c>: instantánea compactada, escrita de forma atómica cuando el log
/// llega a <c>maxIdsRecordados</c> líneas; después el log se vacía. Si el proceso muere entre las
/// dos cosas, al abrir se juntan ambos ficheros y los repetidos no molestan.</item>
/// </list>
/// Se recuerdan los <c>maxIdsRecordados</c> Ids más recientes: los anteriores ya los cubre el offset.
/// </para>
/// </remarks>
public sealed class AlmacenEstadoConsumidor
{
    private readonly string _rutaOffset;
    private readonly string _rutaInstantanea;
    private readonly string _rutaLog;
    private readonly int _maxIdsRecordados;
    private readonly ILogger _logger;
    private readonly HashSet<Guid> _ids = [];
    private readonly Queue<Guid> _orden = new();
    private int _lineasEnLog;

    public AlmacenEstadoConsumidor(string carpeta, string nombreConsumidor, int maxIdsRecordados, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(carpeta);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIdsRecordados, 1);
        if (nombreConsumidor.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || nombreConsumidor.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Nombre de consumidor no válido: «{nombreConsumidor}».", nameof(nombreConsumidor));
        }

        Directory.CreateDirectory(carpeta);
        _rutaOffset = Path.Combine(carpeta, $"{nombreConsumidor}.offset.json");
        _rutaInstantanea = Path.Combine(carpeta, $"{nombreConsumidor}.procesados.json");
        _rutaLog = Path.Combine(carpeta, $"{nombreConsumidor}.procesados.log");
        _maxIdsRecordados = maxIdsRecordados;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Carga los Ids procesados y devuelve el offset guardado (0 si es la primera vez).</summary>
    public async Task<long> CargarAsync(CancellationToken ct)
    {
        _ids.Clear();
        _orden.Clear();
        foreach (var id in await EscrituraAtomica.LeerJsonAsync<List<Guid>>(_rutaInstantanea, ct) ?? [])
        {
            Recordar(id);
        }

        AnexoJsonl.RecortarUltimaLineaCortada(_rutaLog, _logger, _rutaLog);
        _lineasEnLog = 0;
        if (File.Exists(_rutaLog))
        {
            foreach (var linea in await File.ReadAllLinesAsync(_rutaLog, ct))
            {
                if (!Guid.TryParseExact(linea, "N", out var id))
                {
                    // Una línea corrupta no debe tumbar el consumidor: se avisa y se salta. Lo peor que
                    // pasa es que ese Id no conste y, si se relee su evento, se procese otra vez
                    // (lo que «al menos una vez» ya admite).
                    _logger.LogWarning("Línea no válida en {Fichero}; se salta: {Linea}", _rutaLog, linea.Length > 40 ? linea[..40] : linea);
                    continue;
                }

                Recordar(id);
                _lineasEnLog++;
            }
        }

        var estado = await EscrituraAtomica.LeerJsonAsync<EstadoOffset>(_rutaOffset, ct);
        return estado?.Offset ?? 0;
    }

    /// <summary>Indica si el evento ya se procesó (o se desvió a fallidos) antes.</summary>
    public bool YaProcesado(Guid idEvento) => _ids.Contains(idEvento);

    /// <summary>Anota el Id como procesado y lo persiste antes de volver.</summary>
    public async Task MarcarProcesadoAsync(Guid idEvento, CancellationToken ct)
    {
        if (_ids.Contains(idEvento))
        {
            return;
        }

        await AnexoJsonl.AnadirLineaAsync(_rutaLog, System.Text.Encoding.ASCII.GetBytes(idEvento.ToString("N")));
        Recordar(idEvento);
        _lineasEnLog++;

        if (_lineasEnLog >= _maxIdsRecordados)
        {
            await CompactarAsync(ct);
        }
    }

    /// <summary>Lee solo el offset guardado, sin tocar nada (para inspección y pruebas).</summary>
    public static async Task<long> LeerOffsetGuardadoAsync(string carpeta, string nombreConsumidor, CancellationToken ct)
        => (await EscrituraAtomica.LeerJsonAsync<EstadoOffset>(Path.Combine(carpeta, $"{nombreConsumidor}.offset.json"), ct))?.Offset ?? 0;

    /// <summary>Persiste el offset del siguiente evento a leer.</summary>
    public Task GuardarOffsetAsync(long offset, CancellationToken ct)
        => EscrituraAtomica.EscribirJsonAsync(_rutaOffset, new EstadoOffset(offset), ct);

    private async Task CompactarAsync(CancellationToken ct)
    {
        await EscrituraAtomica.EscribirJsonAsync(_rutaInstantanea, _orden.ToArray(), ct);
        await using (new FileStream(_rutaLog, FileMode.Truncate, FileAccess.Write, FileShare.Read))
        {
        }

        _lineasEnLog = 0;
    }

    private void Recordar(Guid id)
    {
        if (!_ids.Add(id))
        {
            return;
        }

        _orden.Enqueue(id);
        while (_orden.Count > _maxIdsRecordados)
        {
            _ids.Remove(_orden.Dequeue());
        }
    }

    private sealed record EstadoOffset(long Offset);
}
