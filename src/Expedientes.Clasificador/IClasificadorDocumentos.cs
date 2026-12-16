using Expedientes.Contratos;

namespace Expedientes.Clasificador;

/// <summary>Resultado ya validado de una clasificación.</summary>
/// <param name="Cliente">Lo que encontró la herramienta de catálogo (no lo que diga el modelo).</param>
/// <param name="FechaLimite">Lo que calculó la herramienta de plazos, si encaja con la categoría.</param>
/// <param name="MotivosRevision">Por qué debe revisarlo una persona, según las herramientas y el código.</param>
/// <param name="Traza">Herramientas usadas, en orden.</param>
public sealed record ResultadoClasificacion(
    CategoriaDocumento Categoria,
    double Confianza,
    CamposExtraidos Campos,
    string Motivo,
    ClienteAsesoria? Cliente = null,
    DateOnly? FechaLimite = null,
    IReadOnlyList<string>? MotivosRevision = null,
    IReadOnlyList<PasoHerramienta>? Traza = null);

/// <summary>
/// Clasifica un documento. La IA vive detrás de esta interfaz: el resto del sistema no sabe
/// si clasifica Claude, unas reglas o un doble de pruebas.
/// </summary>
public interface IClasificadorDocumentos
{
    /// <summary>Nombre corto para auditar quién clasificó («reglas», «claude:modelo»...).</summary>
    string Nombre { get; }

    /// <summary>Clasifica o lanza <see cref="ErrorClasificacionException"/>; nunca devuelve un resultado inventado.</summary>
    Task<ResultadoClasificacion> ClasificarAsync(DocumentoAClasificar documento, CancellationToken ct);
}

/// <summary>La clasificación no se pudo hacer.</summary>
/// <remarks>
/// <see cref="Reintentable"/> distingue lo que puede salir bien más tarde (límite de uso, error 5xx,
/// respuesta mal formada) de lo que no (petición rechazada por la API, negativa del modelo).
/// </remarks>
public sealed class ErrorClasificacionException : Exception
{
    public ErrorClasificacionException(string mensaje, bool reintentable, Exception? interna = null)
        : base(mensaje, interna)
    {
        Reintentable = reintentable;
    }

    public ErrorClasificacionException()
    {
    }

    public ErrorClasificacionException(string mensaje) : base(mensaje)
    {
    }

    public ErrorClasificacionException(string mensaje, Exception interna) : base(mensaje, interna)
    {
    }

    public bool Reintentable { get; }
}
