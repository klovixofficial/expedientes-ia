using System.Security.Cryptography;
using System.Text;

namespace Expedientes.Contratos;

/// <summary>
/// Genera Ids estables a partir de un Id de origen y un propósito.
/// Si un servicio reintenta publicar el evento derivado de otro, el Id sale igual
/// y el buzón lo trata como duplicado: así un reintento no duplica efectos.
/// </summary>
public static class IdDeterminista
{
    /// <summary>Propósito del <see cref="DocumentoClasificado"/> derivado de un <see cref="DocumentoRecibido"/>.</summary>
    public const string PropositoClasificado = "clasificado";

    /// <summary>
    /// Id del <see cref="DocumentoClasificado"/> que corresponde a un <see cref="DocumentoRecibido"/>.
    /// Cualquiera puede comprobar en el buzón si ese documento ya se resolvió.
    /// </summary>
    public static Guid DelClasificado(Guid idDocumentoRecibido) => Desde(idDocumentoRecibido, PropositoClasificado);

    /// <summary>Id derivado de <paramref name="origen"/> para el <paramref name="proposito"/> indicado.</summary>
    public static Guid Desde(Guid origen, string proposito)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proposito);
        Span<byte> entrada = stackalloc byte[16];
        origen.TryWriteBytes(entrada);
        var bytesProposito = Encoding.UTF8.GetBytes(proposito);

        var combinado = new byte[16 + bytesProposito.Length];
        entrada.CopyTo(combinado);
        bytesProposito.CopyTo(combinado, 16);

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(combinado, hash);
        var bytes = hash[..16];

        // Versión 8 (formato propio, RFC 9562) y variante RFC: sigue siendo un UUID válido.
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}
