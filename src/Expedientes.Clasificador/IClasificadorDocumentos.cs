using Expedientes.Contratos;

namespace Expedientes.Clasificador;

/// <summary>Resultado ya validado de una clasificación.</summary>
/// <param name="Cliente">Lo que encontró la herramienta de catálogo (no lo que diga el modelo).</param>
/// <param name="FechaLimite">Lo que calculó la herramienta de plazos.</param>
/// <param name="RevisionSolicitada">Motivo, si se pidió revisión humana con la herramienta.</param>
/// <param name="Traza">Herramientas usadas, en orden.</param>
public sealed record ResultadoClasificacion(
    CategoriaDocumento Categoria,
    double Confianza,
    CamposExtraidos Campos,
    string Motivo,
    ClienteAsesoria? Cliente = null,
    DateOnly? FechaLimite = null,
    string? RevisionSolicitada = null,
    IReadOnlyList<PasoHerramienta>? Traza = null)
{
    /// <summary>Completa el resultado con lo que dejaron las herramientas de la sesión.</summary>
    public ResultadoClasificacion Con(SesionHerramientas sesion)
    {
        ArgumentNullException.ThrowIfNull(sesion);
        return this with
        {
            Cliente = sesion.Cliente,
            FechaLimite = sesion.FechaLimite,
            RevisionSolicitada = sesion.RevisionSolicitada,
            Traza = [.. sesion.Traza],
        };
    }
}

/// <summary>
/// Clasifica un documento. La IA vive detrás de esta interfaz: el resto del sistema no sabe
/// si clasifica Claude, unas reglas o un doble de pruebas.
/// </summary>
public interface IClasificadorDocumentos
{
    /// <summary>Nombre corto para auditar quién clasificó («reglas», «claude:modelo»...).</summary>
    string Nombre { get; }

    /// <summary>Clasifica o lanza <see cref="ErrorClasificacionException"/>; nunca devuelve un resultado inventado.</summary>
    Task<ResultadoClasificacion> ClasificarAsync(string nombreFichero, string texto, CancellationToken ct);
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
