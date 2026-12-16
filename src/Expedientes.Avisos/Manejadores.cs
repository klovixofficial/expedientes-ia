using Expedientes.Contratos;
using Expedientes.Mensajeria;

namespace Expedientes.Avisos;

/// <summary>Avisa de los documentos clasificados que requieren revisión humana; los demás se ignoran.</summary>
public sealed class AvisoRevisionHumana(
    RegistroAvisos registro,
    TimeProvider reloj,
    ILogger<AvisoRevisionHumana> logger) : IManejadorEvento<DocumentoClasificado>
{
    public Task ManejarAsync(DocumentoClasificado evento, ContextoEvento contexto, CancellationToken ct)
    {
        if (!evento.RequiereRevisionHumana)
        {
            logger.LogInformation("Documento {DocumentoId} clasificado sin necesidad de revisión: no hay aviso", evento.DocumentoId);
            return Task.CompletedTask;
        }

        return registro.RegistrarAsync(new Aviso(
            IdDeterminista.Desde(contexto.Sobre.Id, "aviso"),
            TipoAviso.RevisionHumana,
            evento.DocumentoId,
            contexto.Sobre.CorrelacionId,
            evento.MotivoRevision ?? $"Requiere revisión humana. {evento.Motivo}",
            evento.Categoria,
            evento.Confianza,
            reloj.GetUtcNow()), ct);
    }
}

/// <summary>Avisa de un fallo genérico de la cola (versión desconocida, datos ilegibles...).</summary>
public sealed class AvisoMensajeFallido(RegistroAvisos registro, TimeProvider reloj) : IManejadorEvento<MensajeFallido>
{
    public Task ManejarAsync(MensajeFallido evento, ContextoEvento contexto, CancellationToken ct)
        => registro.RegistrarAsync(new Aviso(
            IdDeterminista.Desde(contexto.Sobre.Id, "aviso"),
            TipoAviso.MensajeFallido,
            evento.DocumentoIdOriginal(),
            contexto.Sobre.CorrelacionId,
            $"Mensaje {evento.Original.Tipo} v{evento.Original.Version} desviado tras {evento.Intentos} intentos: {evento.Motivo}",
            null,
            null,
            reloj.GetUtcNow()), ct);
}

/// <summary>
/// Avisa de cada documento cuya clasificación se dio por perdida, salvo que el documento ya esté
/// resuelto: si su <see cref="DocumentoClasificado"/> está en el buzón (se publicó y se perdió la
/// confirmación), avisar de un fallo sería falso.
/// </summary>
public sealed class AvisoClasificacionFallida(
    RegistroAvisos registro,
    ILectorEventos lector,
    TimeProvider reloj,
    ILogger<AvisoClasificacionFallida> logger) : IManejadorEvento<ClasificacionFallida>
{
    public async Task ManejarAsync(ClasificacionFallida evento, ContextoEvento contexto, CancellationToken ct)
    {
        if (await lector.ExisteAsync(Temas.DocumentosClasificados, IdDeterminista.DelClasificado(evento.EventoOriginalId), ct))
        {
            logger.LogInformation("No se avisa del fallo del documento {DocumentoId}: ya está clasificado", evento.DocumentoId);
            return;
        }

        await registro.RegistrarAsync(new Aviso(
            IdDeterminista.Desde(contexto.Sobre.Id, "aviso"),
            TipoAviso.ClasificacionFallida,
            evento.DocumentoId,
            contexto.Sobre.CorrelacionId,
            $"Clasificación fallida tras {evento.Intentos} intentos: {evento.Motivo}",
            null,
            null,
            reloj.GetUtcNow()), ct);
    }
}
