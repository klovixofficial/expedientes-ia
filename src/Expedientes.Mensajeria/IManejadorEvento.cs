using Expedientes.Contratos;

namespace Expedientes.Mensajeria;

/// <summary>Contexto de la entrega que recibe un manejador.</summary>
/// <param name="Sobre">Sobre original, con su CorrelacionId para propagarlo.</param>
/// <param name="Intento">Número de intento (1 = primera vez).</param>
public sealed record ContextoEvento(SobreEvento Sobre, string Tema, long Offset, int Intento);

/// <summary>Lógica de negocio que se ejecuta para cada evento de tipo <typeparamref name="T"/>.</summary>
/// <remarks>
/// La entrega es «al menos una vez»: el consumidor descarta duplicados por Id, pero el manejador
/// debe tolerar ser llamado de nuevo si falló a mitad (por ejemplo, publicando con Ids deterministas).
/// </remarks>
public interface IManejadorEvento<T> where T : IEvento
{
    /// <summary>
    /// Procesa el evento. Si lanza, el consumidor reintenta; si lanza
    /// <see cref="ErrorNoReintentableException"/>, va directo a la cola de fallidos.
    /// </summary>
    Task ManejarAsync(T evento, ContextoEvento contexto, CancellationToken ct);

    /// <summary>
    /// Evento que se deja en la cola de fallidos al agotar los intentos.
    /// Por defecto, un <see cref="MensajeFallido"/> genérico con el sobre original.
    /// </summary>
    SobreEvento CrearSobreFallido(SobreEvento original, string motivo, int intentos, TimeProvider reloj)
        => SobresFallidos.Generico(original, motivo, intentos, reloj);

    /// <summary>
    /// Se consulta justo antes de desviar a fallidos: si el efecto del evento ya consta (por ejemplo,
    /// su resultado se publicó pero se perdió la confirmación), no se publica el fallo.
    /// Por defecto, falso.
    /// </summary>
    Task<bool> YaResueltoAsync(SobreEvento original, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>Error que no se arregla reintentando (petición inválida, datos imposibles...).</summary>
public sealed class ErrorNoReintentableException : Exception
{
    public ErrorNoReintentableException(string mensaje) : base(mensaje)
    {
    }

    public ErrorNoReintentableException(string mensaje, Exception interna) : base(mensaje, interna)
    {
    }

    public ErrorNoReintentableException()
    {
    }
}

/// <summary>Construcción de sobres para la cola de fallidos.</summary>
public static class SobresFallidos
{
    /// <summary>Propósito con el que se deriva el Id del sobre fallido a partir del original.</summary>
    public const string Proposito = "fallido";

    /// <summary>
    /// Sobre genérico de fallo. Su Id se deriva del original, así que desviar dos veces
    /// el mismo evento deja una sola entrada en la cola de fallidos.
    /// </summary>
    public static SobreEvento Generico(SobreEvento original, string motivo, int intentos, TimeProvider reloj)
    {
        ArgumentNullException.ThrowIfNull(original);
        return SobreEvento.Crear(
            IdDeterminista.Desde(original.Id, Proposito),
            new MensajeFallido(original, motivo, intentos),
            original.CorrelacionId,
            original.Id,
            reloj);
    }
}
