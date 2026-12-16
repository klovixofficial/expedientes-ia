using System.Text.RegularExpressions;

namespace Expedientes.Ingesta;

/// <summary>Validación de la entrada de <c>POST /documentos</c>.</summary>
public static partial class ValidadorDocumento
{
    /// <summary>Devuelve los errores por campo; vacío si la petición es válida.</summary>
    public static Dictionary<string, string[]> Validar(PeticionDocumento? peticion, OpcionesIngesta opciones)
    {
        ArgumentNullException.ThrowIfNull(opciones);
        var errores = new Dictionary<string, string[]>();
        if (peticion is null)
        {
            errores["cuerpo"] = ["Falta el cuerpo de la petición."];
            return errores;
        }

        if (string.IsNullOrWhiteSpace(peticion.Texto))
        {
            errores["texto"] = ["El texto es obligatorio."];
        }
        else if (peticion.Texto.Length > opciones.MaxCaracteresTexto)
        {
            errores["texto"] = [$"El texto supera el máximo de {opciones.MaxCaracteresTexto} caracteres."];
        }

        var nombre = peticion.NombreFichero;
        if (string.IsNullOrWhiteSpace(nombre))
        {
            errores["nombreFichero"] = ["El nombre de fichero es obligatorio."];
        }
        else if (nombre.Length > opciones.MaxLongitudNombre)
        {
            errores["nombreFichero"] = [$"El nombre supera los {opciones.MaxLongitudNombre} caracteres."];
        }
        else if (!NombreSeguro().IsMatch(nombre) || nombre.StartsWith('.') || nombre.Contains("..", StringComparison.Ordinal))
        {
            // Solo un nombre, nunca una ruta: sin barras, sin «..» y sin caracteres de control.
            errores["nombreFichero"] = ["Solo letras, cifras, espacios y . _ - ( ); sin rutas."];
        }

        return errores;
    }

    [GeneratedRegex(@"^[\p{L}\p{N} ._()\-]+$")]
    private static partial Regex NombreSeguro();
}
