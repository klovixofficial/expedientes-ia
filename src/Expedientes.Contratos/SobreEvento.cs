using System.Text.Json;

namespace Expedientes.Contratos;

/// <summary>
/// Marca un evento de dominio. Cada evento declara su nombre de tipo y su versión
/// de esquema, que viajan en el sobre para que el consumidor sepa qué está leyendo.
/// </summary>
public interface IEvento
{
    /// <summary>Nombre estable del tipo de evento (no el nombre de la clase .NET).</summary>
    static abstract string TipoEvento { get; }

    /// <summary>Versión del esquema de <c>Datos</c>. Se sube al hacer un cambio incompatible.</summary>
    static abstract int VersionEvento { get; }
}

/// <summary>
/// Sobre común a todos los eventos. El buzón solo entiende el sobre; los datos
/// viajan como JSON opaco para que el broker no dependa de los tipos de dominio.
/// </summary>
/// <param name="Id">Identificador único del evento. Es la clave de idempotencia.</param>
/// <param name="Tipo">Nombre del tipo de evento (<see cref="IEvento.TipoEvento"/>).</param>
/// <param name="Version">Versión del esquema de <paramref name="Datos"/>.</param>
/// <param name="CorrelacionId">Identifica todo el recorrido de un documento entre servicios.</param>
/// <param name="CausacionId">Id del evento que provocó este; nulo si lo originó una petición externa.</param>
/// <param name="OcurridoUtc">Momento en que ocurrió, siempre en UTC.</param>
/// <param name="Datos">Contenido del evento en JSON.</param>
public sealed record SobreEvento(
    Guid Id,
    string Tipo,
    int Version,
    Guid CorrelacionId,
    Guid? CausacionId,
    DateTimeOffset OcurridoUtc,
    JsonElement Datos)
{
    /// <summary>Crea un sobre con un Id nuevo.</summary>
    public static SobreEvento Crear<T>(T datos, Guid correlacionId, Guid? causacionId, TimeProvider reloj)
        where T : IEvento
        => Crear(Guid.CreateVersion7(), datos, correlacionId, causacionId, reloj);

    /// <summary>
    /// Crea un sobre con un Id dado. Se usa con <see cref="IdDeterminista"/> para que
    /// reintentar la misma operación produzca el mismo Id y el buzón descarte el duplicado.
    /// </summary>
    public static SobreEvento Crear<T>(Guid id, T datos, Guid correlacionId, Guid? causacionId, TimeProvider reloj)
        where T : IEvento
    {
        ArgumentNullException.ThrowIfNull(datos);
        ArgumentNullException.ThrowIfNull(reloj);
        var json = JsonSerializer.SerializeToElement(datos, OpcionesJson.Predeterminadas);
        return new SobreEvento(id, T.TipoEvento, T.VersionEvento, correlacionId, causacionId, reloj.GetUtcNow(), json);
    }

    /// <summary>Indica si el sobre lleva un evento del tipo y la versión que entiende <typeparamref name="T"/>.</summary>
    public bool Es<T>() where T : IEvento => Tipo == T.TipoEvento && Version == T.VersionEvento;

    /// <summary>
    /// Deserializa los datos. Lanza <see cref="JsonException"/> si no encajan con el esquema
    /// y <see cref="InvalidOperationException"/> si el tipo o la versión no coinciden.
    /// </summary>
    public T LeerDatos<T>() where T : IEvento
    {
        if (!Es<T>())
        {
            throw new InvalidOperationException(
                $"El sobre es {Tipo} v{Version} y se esperaba {T.TipoEvento} v{T.VersionEvento}.");
        }

        return Datos.Deserialize<T>(OpcionesJson.Predeterminadas)
            ?? throw new JsonException($"Los datos de {Tipo} son nulos.");
    }
}
