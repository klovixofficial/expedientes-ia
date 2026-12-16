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
        return Proyecciones.ActualizarAsync(almacen, evento.DocumentoId, logger, ct, r => r with
        {
            Estado = estado,
            Categoria = evento.Categoria,
            Confianza = evento.Confianza,
            Campos = evento.Campos,
            Motivo = evento.Motivo,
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
        => Proyecciones.ActualizarAsync(almacen, evento.DocumentoId, logger, ct, r => r with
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

        return Proyecciones.ActualizarAsync(almacen, documentoId, logger, ct, r => r with
        {
            Estado = EstadoDocumento.Fallido,
            Motivo = evento.Motivo,
            ActualizadoUtc = reloj.GetUtcNow(),
        });
    }
}

internal static class Proyecciones
{
    public static Task ActualizarAsync(
        AlmacenConBandeja<EstadoIngesta> almacen,
        Guid documentoId,
        ILogger logger,
        CancellationToken ct,
        Func<RegistroDocumento, RegistroDocumento> cambio)
        => almacen.ModificarAsync(estado =>
        {
            if (estado.Documentos.TryGetValue(documentoId, out var registro))
            {
                var nuevo = cambio(registro);
                estado.Documentos[documentoId] = nuevo;
                logger.LogInformation("Documento {DocumentoId} pasa a {Estado}", documentoId, nuevo.Estado);
            }
            else
            {
                // No es de esta ingesta (o se borró): se registra y se sigue, no hay nada que reintentar.
                logger.LogWarning("Llega un resultado para el documento {DocumentoId}, que no consta en la ingesta", documentoId);
            }

            return [];
        }, ct);
}
