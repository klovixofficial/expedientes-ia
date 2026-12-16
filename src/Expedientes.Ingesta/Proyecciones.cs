using Expedientes.Contratos;
using Expedientes.Mensajeria;

namespace Expedientes.Ingesta;

/// <summary>
/// Actualiza el estado de un documento cuando llega su clasificación.
/// Es una proyección: el estado que devuelve la API se deriva de los eventos.
/// </summary>
public sealed class ProyeccionClasificados(
    AlmacenConBandeja<EstadoIngesta> almacen,
    TimeProvider reloj,
    ILogger<ProyeccionClasificados> logger) : IManejadorEvento<DocumentoClasificado>
{
    public Task ManejarAsync(DocumentoClasificado evento, ContextoEvento contexto, CancellationToken ct)
    {
        var estado = evento.RequiereRevisionHumana ? EstadoDocumento.EnRevisionHumana : EstadoDocumento.Clasificado;
        return Proyecciones.AplicarAsync(almacen, evento.DocumentoId, logger, esFallo: false, ct, r => r with
        {
            Estado = estado,
            Categoria = evento.Categoria,
            Confianza = evento.Confianza,
            Campos = evento.Campos,
            Motivo = evento.Motivo,
            Cliente = evento.Cliente,
            FechaLimite = evento.FechaLimite,
            Traza = evento.Traza,
            ActualizadoUtc = reloj.GetUtcNow(),
        });
    }
}

/// <summary>Marca como fallido un documento cuya clasificación se dio por perdida.</summary>
public sealed class ProyeccionFallidos(
    AlmacenConBandeja<EstadoIngesta> almacen,
    TimeProvider reloj,
    ILogger<ProyeccionFallidos> logger) : IManejadorEvento<ClasificacionFallida>
{
    public Task ManejarAsync(ClasificacionFallida evento, ContextoEvento contexto, CancellationToken ct)
        => Proyecciones.AplicarAsync(almacen, evento.DocumentoId, logger, esFallo: true, ct, r => r with
        {
            Estado = EstadoDocumento.Fallido,
            Motivo = evento.Motivo,
            ActualizadoUtc = reloj.GetUtcNow(),
        });
}

/// <summary>
/// Fallo genérico de la cola de fallidos (por ejemplo, una versión que el clasificador no sabe
/// leer). Si el original identifica el documento, se marca como fallido; si no, se avisa en el log.
/// </summary>
public sealed class ProyeccionMensajesFallidos(
    AlmacenConBandeja<EstadoIngesta> almacen,
    TimeProvider reloj,
    ILogger<ProyeccionMensajesFallidos> logger) : IManejadorEvento<MensajeFallido>
{
    public Task ManejarAsync(MensajeFallido evento, ContextoEvento contexto, CancellationToken ct)
    {
        if (evento.DocumentoIdOriginal() is not { } documentoId)
        {
            logger.LogWarning("Mensaje fallido sin documento identificable ({Tipo} v{Version}): {Motivo}",
                evento.Original.Tipo, evento.Original.Version, evento.Motivo);
            return Task.CompletedTask;
        }

        return Proyecciones.AplicarAsync(almacen, documentoId, logger, esFallo: true, ct, r => r with
        {
            Estado = EstadoDocumento.Fallido,
            Motivo = evento.Motivo,
            ActualizadoUtc = reloj.GetUtcNow(),
        });
    }
}

internal static class Proyecciones
{
    /// <summary>
    /// Aplica un resultado al documento. Regla de estados: un resultado de clasificación
    /// (Clasificado o EnRevisionHumana) es final y un fallo NO lo pisa.
    /// </summary>
    /// <remarks>
    /// Los clasificados y los fallidos llegan por temas distintos, sin orden garantizado entre ellos.
    /// Un clasificado es un hecho sobre el documento; un fallo solo dice que un intento se dio por
    /// perdido (puede llegar tarde, o duplicado tras un reintento). Por eso, llegue en el orden que
    /// llegue, gana la clasificación; y un fallo sí puede ser sustituido por una clasificación posterior
    /// (por ejemplo, si se reinyecta el mensaje desde la cola de fallidos).
    /// </remarks>
    public static Task AplicarAsync(
        AlmacenConBandeja<EstadoIngesta> almacen,
        Guid documentoId,
        ILogger logger,
        bool esFallo,
        CancellationToken ct,
        Func<RegistroDocumento, RegistroDocumento> cambio)
        => almacen.ModificarAsync(estado =>
        {
            if (!estado.Documentos.TryGetValue(documentoId, out var registro))
            {
                // No es de esta ingesta (o se borró): se registra y se sigue, no hay nada que reintentar.
                logger.LogWarning("Llega un resultado para el documento {DocumentoId}, que no consta en la ingesta", documentoId);
                return Cambio.Ninguno;
            }

            if (esFallo && registro.Estado is EstadoDocumento.Clasificado or EstadoDocumento.EnRevisionHumana)
            {
                logger.LogInformation("Se ignora un fallo del documento {DocumentoId}: ya está {Estado} y ese estado es final",
                    documentoId, registro.Estado);
                return Cambio.Ninguno;
            }

            var nuevo = cambio(registro);
            if (MismoContenido(nuevo, registro))
            {
                return Cambio.Ninguno;
            }

            estado.Documentos[documentoId] = nuevo;
            logger.LogInformation("Documento {DocumentoId} pasa a {Estado}", documentoId, nuevo.Estado);
            return Cambio.SoloEstado;
        }, ct);

    /// <summary>
    /// Igualdad por contenido, sin la hora de actualización. La traza es una lista: la igualdad de
    /// los <c>record</c> la compararía por referencia y siempre parecería distinta.
    /// </summary>
    internal static bool MismoContenido(RegistroDocumento a, RegistroDocumento b)
        => a with { ActualizadoUtc = default, Traza = null } == b with { ActualizadoUtc = default, Traza = null }
           && (a.Traza ?? []).SequenceEqual(b.Traza ?? []);
}
