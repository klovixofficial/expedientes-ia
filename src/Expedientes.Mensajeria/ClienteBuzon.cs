using System.Net.Http.Json;
using Expedientes.Contratos;

namespace Expedientes.Mensajeria;

/// <summary>
/// Publica eventos en un tema. Es el punto de cambio para pasar a un broker gestionado:
/// una implementación sobre Kafka o RabbitMQ sustituye a <see cref="ClienteBuzon"/> sin tocar los servicios.
/// </summary>
public interface IPublicadorEventos
{
    /// <summary>
    /// Añade el evento al final del tema. Es idempotente por <see cref="SobreEvento.Id"/>:
    /// publicar dos veces el mismo Id no lo duplica.
    /// </summary>
    Task<RespuestaPublicacion> PublicarAsync(string tema, SobreEvento sobre, CancellationToken ct);
}

/// <summary>Lee eventos de un tema a partir de un offset.</summary>
public interface ILectorEventos
{
    /// <summary>Devuelve como mucho <paramref name="max"/> eventos con offset mayor o igual que <paramref name="desde"/>.</summary>
    Task<IReadOnlyList<EventoConOffset>> LeerAsync(string tema, long desde, int max, CancellationToken ct);

    /// <summary>Indica si el tema ya contiene un evento con ese Id.</summary>
    Task<bool> ExisteAsync(string tema, Guid idEvento, CancellationToken ct);
}

/// <summary>Cliente HTTP del buzón. Crea el <see cref="HttpClient"/> en cada llamada desde la fábrica.</summary>
public sealed class ClienteBuzon(IHttpClientFactory fabrica) : IPublicadorEventos, ILectorEventos
{
    /// <summary>Nombre del cliente registrado en <see cref="IHttpClientFactory"/>.</summary>
    public const string NombreCliente = "buzon";

    public async Task<RespuestaPublicacion> PublicarAsync(string tema, SobreEvento sobre, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sobre);
        var cliente = fabrica.CreateClient(NombreCliente);
        using var respuesta = await cliente.PostAsJsonAsync(
            $"temas/{Uri.EscapeDataString(tema)}/eventos", sobre, OpcionesJson.Predeterminadas, ct);

        if (!respuesta.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"El buzón respondió {(int)respuesta.StatusCode} al publicar en «{tema}».", null, respuesta.StatusCode);
        }

        return await respuesta.Content.ReadFromJsonAsync<RespuestaPublicacion>(OpcionesJson.Predeterminadas, ct)
            ?? throw new HttpRequestException($"El buzón devolvió una respuesta vacía al publicar en «{tema}».");
    }

    public async Task<IReadOnlyList<EventoConOffset>> LeerAsync(string tema, long desde, int max, CancellationToken ct)
    {
        var cliente = fabrica.CreateClient(NombreCliente);
        var respuesta = await cliente.GetFromJsonAsync<RespuestaLectura>(
            $"temas/{Uri.EscapeDataString(tema)}/eventos?desde={desde}&max={max}", OpcionesJson.Predeterminadas, ct);
        return respuesta?.Eventos ?? throw new HttpRequestException($"El buzón devolvió una respuesta vacía al leer «{tema}».");
    }

    public async Task<bool> ExisteAsync(string tema, Guid idEvento, CancellationToken ct)
    {
        var cliente = fabrica.CreateClient(NombreCliente);
        using var respuesta = await cliente.GetAsync($"temas/{Uri.EscapeDataString(tema)}/eventos/{idEvento}", ct);
        return respuesta.StatusCode switch
        {
            System.Net.HttpStatusCode.OK => true,
            System.Net.HttpStatusCode.NotFound => false,
            _ => throw new HttpRequestException(
                $"El buzón respondió {(int)respuesta.StatusCode} al buscar un evento en «{tema}».", null, respuesta.StatusCode),
        };
    }
}
