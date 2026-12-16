using System.Text.Json;
using Expedientes.Contratos;

namespace Expedientes.Mensajeria;

/// <summary>
/// Escritura «todo o nada» de un fichero: se escribe un temporal, se fuerza a disco
/// y se renombra encima del original. Si el proceso muere a mitad, queda el fichero
/// anterior intacto, nunca uno a medias.
/// </summary>
/// <remarks>
/// Quien llama debe serializar las escrituras a una misma ruta: el temporal es único por ruta.
/// </remarks>
public static class EscrituraAtomica
{
    private const int IntentosRenombrado = 5;

    /// <summary>Sustituye el contenido de <paramref name="ruta"/> de forma atómica.</summary>
    public static async Task EscribirAsync(string ruta, ReadOnlyMemory<byte> contenido, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruta);
        var temporal = ruta + ".tmp";

        await using (var fichero = new FileStream(temporal, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await fichero.WriteAsync(contenido, ct);
            // Flush(true) pide al sistema operativo que vacíe también su caché: sin esto,
            // un apagón justo después del renombrado podría dejar un fichero vacío.
            fichero.Flush(flushToDisk: true);
        }

        // En Windows, un antivirus o un indexador puede tener el destino abierto un instante.
        // Se reintenta poco y deprisa; si persiste, el error sube (nada falla en silencio).
        for (var intento = 1; ; intento++)
        {
            try
            {
                File.Move(temporal, ruta, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && intento < IntentosRenombrado)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20 * intento), ct);
            }
        }
    }

    /// <summary>Serializa <paramref name="valor"/> con las opciones comunes y lo escribe de forma atómica.</summary>
    public static Task EscribirJsonAsync<T>(string ruta, T valor, CancellationToken ct)
        => EscribirAsync(ruta, JsonSerializer.SerializeToUtf8Bytes(valor, OpcionesJson.Predeterminadas), ct);

    /// <summary>Lee un JSON escrito con <see cref="EscribirJsonAsync{T}"/>; devuelve el valor por defecto si no existe.</summary>
    public static async Task<T?> LeerJsonAsync<T>(string ruta, CancellationToken ct)
    {
        if (!File.Exists(ruta))
        {
            return default;
        }

        await using var fichero = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await JsonSerializer.DeserializeAsync<T>(fichero, OpcionesJson.Predeterminadas, ct);
    }
}
