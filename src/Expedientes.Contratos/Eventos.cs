namespace Expedientes.Contratos;

/// <summary>Categorías cerradas. La IA solo puede devolver una de estas; cualquier otra cosa es un fallo.</summary>
public enum CategoriaDocumento
{
    Factura,
    Nomina,
    NotificacionHacienda,
    NotificacionSeguridadSocial,
    Contrato,
    Otro,
}

/// <summary>Datos extraídos del documento. Todos opcionales: lo que no aparece, va nulo.</summary>
public sealed record CamposExtraidos(string? Nif, decimal? Importe, DateOnly? Fecha, string? Organismo)
{
    /// <summary>Ningún campo extraído.</summary>
    public static CamposExtraidos Vacios { get; } = new(null, null, null, null);
}

/// <summary>Un documento ha entrado por la API de ingesta y espera clasificación.</summary>
public sealed record DocumentoRecibido(Guid DocumentoId, string NombreFichero, string Texto) : IEvento
{
    public static string TipoEvento => "DocumentoRecibido";
    public static int VersionEvento => 1;
}

/// <summary>Resultado de la clasificación de un documento.</summary>
/// <param name="RequiereRevisionHumana">Verdadero si la confianza quedó por debajo del umbral configurado.</param>
/// <param name="Clasificador">Qué implementación clasificó (reglas o IA), para auditar.</param>
public sealed record DocumentoClasificado(
    Guid DocumentoId,
    CategoriaDocumento Categoria,
    double Confianza,
    CamposExtraidos Campos,
    string Motivo,
    bool RequiereRevisionHumana,
    string Clasificador) : IEvento
{
    public static string TipoEvento => "DocumentoClasificado";
    public static int VersionEvento => 1;
}

/// <summary>
/// La clasificación de un documento se dio por perdida tras agotar los intentos.
/// Es lo que deja el clasificador en <see cref="Temas.DocumentosRecibidosFallidos"/>.
/// </summary>
public sealed record ClasificacionFallida(Guid DocumentoId, string Motivo, int Intentos, Guid EventoOriginalId) : IEvento
{
    public static string TipoEvento => "ClasificacionFallida";
    public static int VersionEvento => 1;
}

/// <summary>
/// Envoltorio genérico para la cola de fallidos cuando el consumidor no sabe construir
/// un evento más específico (por ejemplo, si el original ni siquiera se pudo leer).
/// </summary>
public sealed record MensajeFallido(SobreEvento Original, string Motivo, int Intentos) : IEvento
{
    public static string TipoEvento => "MensajeFallido";
    public static int VersionEvento => 1;

    /// <summary>
    /// Id del documento afectado, si el original lo lleva en <c>documentoId</c>. Se lee del JSON
    /// sin deserializar el tipo, para que funcione también con versiones que no sabemos leer.
    /// </summary>
    public Guid? DocumentoIdOriginal()
        => Original.Datos.ValueKind == System.Text.Json.JsonValueKind.Object
           && Original.Datos.TryGetProperty("documentoId", out var id)
           && id.ValueKind == System.Text.Json.JsonValueKind.String
           && id.TryGetGuid(out var guid)
            ? guid
            : null;
}
