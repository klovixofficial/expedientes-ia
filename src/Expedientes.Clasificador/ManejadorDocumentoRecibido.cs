using System.Globalization;
using System.Text.Json;
using Expedientes.Contratos;
using Expedientes.Mensajeria;
using Microsoft.Extensions.Options;

namespace Expedientes.Clasificador;

/// <summary>Ajustes del servicio clasificador (sección <c>Clasificador</c>).</summary>
public sealed class OpcionesClasificador
{
    public const string Seccion = "Clasificador";

    /// <summary>Por debajo de esta confianza, el documento pasa a revisión humana.</summary>
    public double UmbralConfianza { get; set; } = 0.75;
}

/// <summary>Clasifica cada <see cref="DocumentoRecibido"/> y publica <see cref="DocumentoClasificado"/>.</summary>
/// <remarks>
/// Publica directamente, sin bandeja de salida: este servicio no guarda estado propio que pueda
/// quedar desalineado con el evento. Si la publicación falla, el consumidor reintenta y, como el
/// Id del evento se deriva del original, el buzón descarta cualquier duplicado.
/// </remarks>
public sealed class ManejadorDocumentoRecibido(
    IClasificadorDocumentos clasificador,
    IPublicadorEventos publicador,
    ILectorEventos lector,
    IOptions<OpcionesClasificador> opciones,
    TimeProvider reloj,
    ILogger<ManejadorDocumentoRecibido> logger) : IManejadorEvento<DocumentoRecibido>
{
    private const string PropositoClasificado = "clasificado";

    public async Task ManejarAsync(DocumentoRecibido evento, ContextoEvento contexto, CancellationToken ct)
    {
        ResultadoClasificacion resultado;
        try
        {
            var documento = new DocumentoAClasificar(
                evento.NombreFichero, evento.Texto, DateOnly.FromDateTime(contexto.Sobre.OcurridoUtc.UtcDateTime));
            resultado = await clasificador.ClasificarAsync(documento, ct);
        }
        catch (ErrorClasificacionException ex) when (!ex.Reintentable)
        {
            throw new ErrorNoReintentableException(ex.Message, ex);
        }

        var umbral = opciones.Value.UmbralConfianza;
        // A revisión si la confianza no llega al umbral o si las herramientas o el código lo piden.
        // El motivo que verá la persona es el verdadero, uno por cada causa.
        var motivosRevision = new List<string>();
        if (resultado.Confianza < umbral)
        {
            motivosRevision.Add(string.Create(CultureInfo.GetCultureInfo("es-ES"),
                $"Confianza {resultado.Confianza:0.00} por debajo del umbral {umbral:0.00}."));
        }

        motivosRevision.AddRange(resultado.MotivosRevision ?? []);
        var requiereRevision = motivosRevision.Count > 0;
        var clasificado = new DocumentoClasificado(
            evento.DocumentoId,
            resultado.Categoria,
            resultado.Confianza,
            resultado.Campos,
            resultado.Motivo,
            requiereRevision,
            clasificador.Nombre,
            resultado.Cliente,
            resultado.FechaLimite,
            resultado.Traza ?? [],
            requiereRevision ? string.Join(" ", motivosRevision) : null);

        var sobre = SobreEvento.Crear(
            IdClasificado(contexto.Sobre),
            clasificado,
            contexto.Sobre.CorrelacionId,
            contexto.Sobre.Id,
            reloj);
        await publicador.PublicarAsync(Temas.DocumentosClasificados, sobre, ct);

        logger.LogInformation(
            "Documento {DocumentoId} clasificado como {Categoria} con confianza {Confianza:0.00} (umbral {Umbral:0.00}); cliente {Cliente}, fecha límite {FechaLimite}, {Herramientas} herramientas; revisión humana: {RequiereRevision}",
            evento.DocumentoId, resultado.Categoria, resultado.Confianza, umbral, resultado.Cliente?.Codigo, resultado.FechaLimite,
            resultado.Traza?.Count ?? 0, requiereRevision);
    }

    /// <summary>
    /// Si el clasificado de este documento ya está en el buzón (se publicó y se perdió la confirmación),
    /// el documento está resuelto y no debe aparecer también como fallido.
    /// </summary>
    public Task<bool> YaResueltoAsync(SobreEvento original, CancellationToken ct)
        => lector.ExisteAsync(Temas.DocumentosClasificados, IdClasificado(original), ct);

    private static Guid IdClasificado(SobreEvento original) => IdDeterminista.Desde(original.Id, PropositoClasificado);

    /// <summary>En vez del sobre genérico, deja un <see cref="ClasificacionFallida"/> con el Id del documento.</summary>
    public SobreEvento CrearSobreFallido(SobreEvento original, string motivo, int intentos, TimeProvider relojFallo)
    {
        ArgumentNullException.ThrowIfNull(original);
        try
        {
            var documento = original.LeerDatos<DocumentoRecibido>();
            return SobreEvento.Crear(
                IdDeterminista.Desde(original.Id, SobresFallidos.Proposito),
                new ClasificacionFallida(documento.DocumentoId, motivo, intentos, original.Id),
                original.CorrelacionId,
                original.Id,
                relojFallo);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Si ni siquiera se puede leer el original, se deja el fallo genérico con el sobre entero.
            return SobresFallidos.Generico(original, motivo, intentos, relojFallo);
        }
    }
}
