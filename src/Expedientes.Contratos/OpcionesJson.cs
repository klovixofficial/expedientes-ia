using System.Text.Json;
using System.Text.Json.Serialization;

namespace Expedientes.Contratos;

/// <summary>Opciones de serialización compartidas por todos los servicios.</summary>
public static class OpcionesJson
{
    /// <summary>camelCase, enumeraciones como texto y sin números en cadenas.</summary>
    public static JsonSerializerOptions Predeterminadas { get; } = Crear();

    /// <summary>Aplica las mismas reglas a unas opciones existentes (p. ej. las de ASP.NET Core).</summary>
    public static void Aplicar(JsonSerializerOptions opciones)
    {
        ArgumentNullException.ThrowIfNull(opciones);
        opciones.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        opciones.PropertyNameCaseInsensitive = true;
        opciones.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        // Un nulo donde el contrato dice «no nulo», o un parámetro obligatorio que falta, es un
        // error al leer, no un objeto a medias que explota más tarde lejos de su causa.
        opciones.RespectNullableAnnotations = true;
        opciones.RespectRequiredConstructorParameters = true;
        opciones.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
    }

    private static JsonSerializerOptions Crear()
    {
        var opciones = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Aplicar(opciones);
        opciones.MakeReadOnly(populateMissingResolver: true);
        return opciones;
    }
}
