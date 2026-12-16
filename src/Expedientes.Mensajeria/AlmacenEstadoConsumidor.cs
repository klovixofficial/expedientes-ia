namespace Expedientes.Mensajeria;

/// <summary>
/// Estado persistente de un consumidor: el offset por el que va y los Ids ya procesados.
/// </summary>
/// <remarks>
/// Son dos ficheros a propósito. El orden es: procesar → guardar el Id → guardar el offset.
/// Si el proceso muere entre los dos últimos pasos, al volver se relee el evento, pero su Id
/// ya consta como procesado y no se repite el efecto. Con un único fichero, ese hueco no existiría
/// pero tampoco protegería de las entregas duplicadas que puede hacer cualquier broker.
/// El conjunto de Ids se limita a los <c>maxIdsRecordados</c> más recientes: los más antiguos
/// ya quedan cubiertos por el offset.
/// </remarks>
public sealed class AlmacenEstadoConsumidor
{
    private readonly string _rutaOffset;
    private readonly string _rutaIds;
    private readonly int _maxIdsRecordados;
    private readonly HashSet<Guid> _ids = [];
    private readonly Queue<Guid> _orden = new();

    public AlmacenEstadoConsumidor(string carpeta, string nombreConsumidor, int maxIdsRecordados)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(carpeta);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIdsRecordados, 1);
        if (nombreConsumidor.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || nombreConsumidor.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Nombre de consumidor no válido: «{nombreConsumidor}».", nameof(nombreConsumidor));
        }

        Directory.CreateDirectory(carpeta);
        _rutaOffset = Path.Combine(carpeta, $"{nombreConsumidor}.offset.json");
        _rutaIds = Path.Combine(carpeta, $"{nombreConsumidor}.procesados.json");
        _maxIdsRecordados = maxIdsRecordados;
    }

    /// <summary>Carga los Ids procesados y devuelve el offset guardado (0 si es la primera vez).</summary>
    public async Task<long> CargarAsync(CancellationToken ct)
    {
        _ids.Clear();
        _orden.Clear();
        foreach (var id in await EscrituraAtomica.LeerJsonAsync<List<Guid>>(_rutaIds, ct) ?? [])
        {
            if (_ids.Add(id))
            {
                _orden.Enqueue(id);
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
        if (!_ids.Add(idEvento))
        {
            return;
        }

        _orden.Enqueue(idEvento);
        while (_orden.Count > _maxIdsRecordados)
        {
            _ids.Remove(_orden.Dequeue());
        }

        await EscrituraAtomica.EscribirJsonAsync(_rutaIds, _orden.ToArray(), ct);
    }

    /// <summary>Persiste el offset del siguiente evento a leer.</summary>
    public Task GuardarOffsetAsync(long offset, CancellationToken ct)
        => EscrituraAtomica.EscribirJsonAsync(_rutaOffset, new EstadoOffset(offset), ct);

    private sealed record EstadoOffset(long Offset);
}
