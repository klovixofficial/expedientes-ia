using System.Text.Json;
using Expedientes.Contratos;
using Expedientes.Mensajeria;

namespace Expedientes.Avisos;

/// <summary>Por qué se avisa a una persona.</summary>
public enum TipoAviso
{
    RevisionHumana,
    ClasificacionFallida,
    MensajeFallido,
}

/// <summary>Aviso estructurado: lo que una persona tiene que mirar y por qué.</summary>
/// <param name="Id">Derivado del evento que lo provoca: si se repite, el Id coincide y se puede deduplicar.</param>
/// <param name="DocumentoId">Nulo solo si el mensaje fallido no permite saber de qué documento era.</param>
public sealed record Aviso(
    Guid Id,
    TipoAviso Tipo,
    Guid? DocumentoId,
    Guid CorrelacionId,
    string Motivo,
    CategoriaDocumento? Categoria,
    double? Confianza,
    DateTimeOffset CreadoUtc);

/// <summary>
/// Guarda los avisos en un JSONL (una línea por aviso) y los deja en el log como advertencias.
/// En producción, aquí iría el envío por correo, Teams o una cola de tareas.
/// </summary>
public sealed class RegistroAvisos : IDisposable
{
    private readonly string _ruta;
    private readonly ILogger<RegistroAvisos> _logger;
    private readonly SemaphoreSlim _cerrojo = new(1, 1);

    public RegistroAvisos(OpcionesServicio servicio, ILogger<RegistroAvisos> logger)
    {
        ArgumentNullException.ThrowIfNull(servicio);
        _ruta = Path.Combine(servicio.CarpetaDatos, "avisos.jsonl");
        _logger = logger;
    }

    public async Task RegistrarAsync(Aviso aviso, CancellationToken ct)
    {
        var linea = JsonSerializer.Serialize(aviso, OpcionesJson.Predeterminadas) + "\n";
        await _cerrojo.WaitAsync(ct);
        try
        {
            await using var fichero = new FileStream(_ruta, FileMode.Append, FileAccess.Write, FileShare.Read);
            await fichero.WriteAsync(System.Text.Encoding.UTF8.GetBytes(linea), CancellationToken.None);
            fichero.Flush(flushToDisk: true);
        }
        finally
        {
            _cerrojo.Release();
        }

        _logger.LogWarning(
            "AVISO {TipoAviso} documento {DocumentoId}: {Motivo} (categoría {Categoria}, confianza {Confianza})",
            aviso.Tipo, aviso.DocumentoId, aviso.Motivo, aviso.Categoria, aviso.Confianza);
    }

    /// <summary>Lee los avisos guardados, sin duplicados por Id. Ignora una última línea cortada.</summary>
    public async Task<IReadOnlyList<Aviso>> LeerAsync(CancellationToken ct)
    {
        if (!File.Exists(_ruta))
        {
            return [];
        }

        await _cerrojo.WaitAsync(ct);
        string[] lineas;
        try
        {
            lineas = await File.ReadAllLinesAsync(_ruta, ct);
        }
        finally
        {
            _cerrojo.Release();
        }

        var avisos = new List<Aviso>();
        var vistos = new HashSet<Guid>();
        foreach (var linea in lineas.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            try
            {
                var aviso = JsonSerializer.Deserialize<Aviso>(linea, OpcionesJson.Predeterminadas);
                if (aviso is not null && vistos.Add(aviso.Id))
                {
                    avisos.Add(aviso);
                }
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Línea de avisos ilegible; se omite");
            }
        }

        return avisos;
    }

    public void Dispose() => _cerrojo.Dispose();
}
