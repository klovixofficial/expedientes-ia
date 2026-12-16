namespace Expedientes.Contratos;

/// <summary>
/// Nombres de los temas del buzón. Son parte del contrato entre servicios:
/// cambiarlos rompe a los consumidores, así que viven en un único sitio.
/// </summary>
public static class Temas
{
    /// <summary>Documentos que han entrado por la API de ingesta.</summary>
    public const string DocumentosRecibidos = "documentos.recibidos";

    /// <summary>Resultado de la clasificación (incluye los que requieren revisión humana).</summary>
    public const string DocumentosClasificados = "documentos.clasificados";

    /// <summary>Sufijo de la cola de fallidos de cualquier tema.</summary>
    public const string SufijoFallidos = ".fallidos";

    /// <summary>Cola de fallidos de <see cref="DocumentosRecibidos"/>.</summary>
    public const string DocumentosRecibidosFallidos = DocumentosRecibidos + SufijoFallidos;

    /// <summary>Cola de fallidos de <see cref="DocumentosClasificados"/> (la llenan la proyección y los avisos).</summary>
    public const string DocumentosClasificadosFallidos = DocumentosClasificados + SufijoFallidos;

    /// <summary>Todas las colas de fallidos del sistema. Las consume el servicio de avisos.</summary>
    public static IReadOnlyList<string> ColasDeFallidos { get; } = [DocumentosRecibidosFallidos, DocumentosClasificadosFallidos];

    /// <summary>Indica si el tema es una cola de fallidos (y, por tanto, no tiene otra detrás).</summary>
    public static bool EsColaDeFallidos(string tema) => tema.EndsWith(SufijoFallidos, StringComparison.Ordinal);

    /// <summary>Devuelve el nombre de la cola de fallidos de un tema.</summary>
    public static string Fallidos(string tema) => tema + SufijoFallidos;
}
