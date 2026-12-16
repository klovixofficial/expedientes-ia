using Microsoft.Extensions.Logging;

namespace Expedientes.Mensajeria;

/// <summary>
/// Ficheros de «solo añadir»: una línea por registro, terminada en salto de línea.
/// </summary>
/// <remarks>
/// Añadir una línea no es atómico: si el proceso muere a mitad, queda una última línea cortada.
/// La regla es que un registro solo existe si su línea terminó entera en disco; al abrir, la
/// línea cortada se recorta (y se avisa) para que la siguiente no se pegue a la basura.
/// Es el mismo criterio que usa el buzón con sus temas.
/// </remarks>
public static class AnexoJsonl
{
    private const int TamanoBloque = 4096;

    /// <summary>Recorta una última línea sin terminar. Devuelve los bytes descartados (0 si no había).</summary>
    public static long RecortarUltimaLineaCortada(string ruta, ILogger logger, string descripcion)
    {
        ArgumentNullException.ThrowIfNull(logger);
        if (!File.Exists(ruta))
        {
            return 0;
        }

        using var fichero = new FileStream(ruta, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var longitud = fichero.Length;
        if (longitud == 0)
        {
            return 0;
        }

        // Se busca hacia atrás, por bloques, el último salto de línea: no se lee el fichero entero.
        var bloque = new byte[TamanoBloque];
        var fin = longitud;
        long ultimoSalto = -1;
        while (fin > 0 && ultimoSalto < 0)
        {
            var inicio = Math.Max(0, fin - TamanoBloque);
            var cantidad = (int)(fin - inicio);
            fichero.Seek(inicio, SeekOrigin.Begin);
            fichero.ReadExactly(bloque, 0, cantidad);
            var indice = Array.LastIndexOf(bloque, (byte)'\n', cantidad - 1, cantidad);
            if (indice >= 0)
            {
                ultimoSalto = inicio + indice;
            }

            fin = inicio;
        }

        var valido = ultimoSalto + 1;
        if (valido == longitud)
        {
            return 0;
        }

        fichero.SetLength(valido);
        fichero.Flush(flushToDisk: true);
        logger.LogWarning("{Fichero}: se descarta una última línea cortada de {Bytes} bytes (escritura interrumpida)",
            descripcion, longitud - valido);
        return longitud - valido;
    }

    /// <summary>Añade una línea (el salto lo pone este método) y la fuerza a disco antes de volver.</summary>
    public static Task AnadirLineaAsync(string ruta, ReadOnlyMemory<byte> linea)
        => AnadirLineaAsync(ruta, linea, envolver: null);

    /// <param name="envolver">Solo para pruebas: envuelve el flujo de escritura (por ejemplo, para que falle a mitad).</param>
    internal static async Task AnadirLineaAsync(string ruta, ReadOnlyMemory<byte> linea, Func<Stream, Stream>? envolver)
    {
        var bytes = new byte[linea.Length + 1];
        linea.CopyTo(bytes);
        bytes[^1] = (byte)'\n';

        await using var fichero = new FileStream(ruta, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        var inicio = fichero.Seek(0, SeekOrigin.End);
        try
        {
            // Sin cancelación: una línea empezada se termina.
            var destino = envolver?.Invoke(fichero) ?? fichero;
            await destino.WriteAsync(bytes, CancellationToken.None);
            fichero.Flush(flushToDisk: true);
        }
        catch
        {
            // Disco lleno o similar: se deshace lo escrito a medias, como en el buzón, para no
            // dejar una línea rota delante de la siguiente. El error sube.
            fichero.SetLength(inicio);
            throw;
        }
    }
}
