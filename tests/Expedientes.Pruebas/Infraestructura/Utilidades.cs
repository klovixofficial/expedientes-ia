using System.Diagnostics;

namespace Expedientes.Pruebas.Infraestructura;

/// <summary>Carpeta temporal propia de cada prueba; se borra al terminar.</summary>
public sealed class CarpetaTemporal : IDisposable
{
    public CarpetaTemporal()
    {
        Ruta = Path.Combine(Path.GetTempPath(), "expedientes-pruebas", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Ruta);
    }

    public string Ruta { get; }

    public string Sub(string nombre) => Path.Combine(Ruta, nombre);

    public void Dispose()
    {
        // Algún fichero puede seguir abierto un instante tras parar los servicios.
        for (var intento = 0; intento < 5; intento++)
        {
            try
            {
                if (Directory.Exists(Ruta))
                {
                    Directory.Delete(Ruta, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }
}

/// <summary>Esperas con plazo y sondeo: nunca una pausa fija «por si acaso».</summary>
public static class Esperar
{
    /// <summary>Holgado a propósito: en un runner de CI lento, mejor esperar de más que fallar por nada.</summary>
    public static readonly TimeSpan PlazoPorDefecto = TimeSpan.FromSeconds(30);

    public static async Task HastaQueAsync(Func<Task<bool>> condicion, string descripcion, TimeSpan? plazo = null)
    {
        var limite = plazo ?? PlazoPorDefecto;
        var cronometro = Stopwatch.StartNew();
        while (true)
        {
            if (await condicion())
            {
                return;
            }

            if (cronometro.Elapsed > limite)
            {
                throw new TimeoutException($"No se cumplió en {limite.TotalSeconds:0.#} s: {descripcion}");
            }

            await Task.Delay(25);
        }
    }

    public static Task HastaQueAsync(Func<bool> condicion, string descripcion, TimeSpan? plazo = null)
        => HastaQueAsync(() => Task.FromResult(condicion()), descripcion, plazo);
}
