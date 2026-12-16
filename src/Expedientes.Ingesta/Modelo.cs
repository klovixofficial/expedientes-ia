using Expedientes.Contratos;

namespace Expedientes.Ingesta;

/// <summary>Estado visible de un documento para quien lo envió.</summary>
public enum EstadoDocumento
{
    Recibido,
    Clasificado,
    EnRevisionHumana,
    Fallido,
}

/// <summary>Lo que guarda la ingesta de cada documento.</summary>
public sealed record RegistroDocumento(
    Guid Id,
    string NombreFichero,
    string Texto,
    Guid CorrelacionId,
    EstadoDocumento Estado,
    DateTimeOffset RecibidoUtc,
    DateTimeOffset ActualizadoUtc,
    CategoriaDocumento? Categoria = null,
    double? Confianza = null,
    CamposExtraidos? Campos = null,
    string? Motivo = null,
    ClienteAsesoria? Cliente = null,
    DateOnly? FechaLimite = null,
    IReadOnlyList<PasoHerramienta>? Traza = null);

/// <summary>Estado completo del servicio. Se persiste junto a su bandeja de salida.</summary>
public sealed class EstadoIngesta
{
    public Dictionary<Guid, RegistroDocumento> Documentos { get; init; } = [];
}

/// <summary>Cuerpo de <c>POST /documentos</c>.</summary>
/// <remarks>Ambos opcionales para el deserializador: los valida <see cref="ValidadorDocumento"/> con mensajes por campo.</remarks>
public sealed record PeticionDocumento(string? NombreFichero = null, string? Texto = null);

/// <summary>Respuesta 202 de <c>POST /documentos</c>.</summary>
public sealed record RespuestaAlta(Guid Id, EstadoDocumento Estado, Guid CorrelacionId);

/// <summary>Respuesta de <c>GET /documentos/{id}</c>. No devuelve el texto: solo el resultado.</summary>
public sealed record VistaDocumento(
    Guid Id,
    string NombreFichero,
    EstadoDocumento Estado,
    CategoriaDocumento? Categoria,
    double? Confianza,
    CamposExtraidos? Campos,
    string? Motivo,
    ClienteAsesoria? Cliente,
    DateOnly? FechaLimite,
    IReadOnlyList<PasoHerramienta>? Traza,
    Guid CorrelacionId,
    DateTimeOffset RecibidoUtc,
    DateTimeOffset ActualizadoUtc)
{
    public static VistaDocumento Desde(RegistroDocumento r) => new(
        r.Id, r.NombreFichero, r.Estado, r.Categoria, r.Confianza, r.Campos, r.Motivo, r.Cliente, r.FechaLimite, r.Traza,
        r.CorrelacionId, r.RecibidoUtc, r.ActualizadoUtc);
}

/// <summary>Límites de entrada (sección <c>Ingesta</c>).</summary>
public sealed class OpcionesIngesta
{
    public const string Seccion = "Ingesta";

    public int MaxCaracteresTexto { get; set; } = 100_000;

    public int MaxLongitudNombre { get; set; } = 200;
}
