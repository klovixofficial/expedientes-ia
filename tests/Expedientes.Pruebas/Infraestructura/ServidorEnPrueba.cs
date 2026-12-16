using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Expedientes.Pruebas.Infraestructura;

/// <summary>
/// Levanta un servicio real en Kestrel, en un puerto libre y con su carpeta temporal, usando
/// el mismo método estático que su <c>Program.cs</c>. Sin el paquete Mvc.Testing.
/// </summary>
public sealed class ServidorEnPrueba : IAsyncDisposable
{
    private ServidorEnPrueba(WebApplication app, Uri direccion)
    {
        App = app;
        Direccion = direccion;
        Cliente = new HttpClient { BaseAddress = direccion, Timeout = TimeSpan.FromSeconds(10) };
    }

    /// <summary>Argumento de línea de órdenes que el host lee antes de cargar appsettings.json.</summary>
    public const string ArgumentoSinRecarga = "--hostBuilder:reloadConfigOnChange=false";

    public WebApplication App { get; }

    public Uri Direccion { get; }

    public HttpClient Cliente { get; }

    public static async Task<ServidorEnPrueba> ArrancarAsync(
        Func<string[], Action<WebApplicationBuilder>?, WebApplication> construir,
        string carpetaDatos,
        IReadOnlyDictionary<string, string?>? ajustes = null,
        Action<IServiceCollection>? servicios = null)
    {
        // Sin vigilar ficheros de configuración: en Linux cada vigilante consume instancias de inotify,
        // y una batería que levanta decenas de servidores puede agotar el límite del sistema.
        var app = construir([ArgumentoSinRecarga], builder =>
        {
            var configuracion = new Dictionary<string, string?>
            {
                ["Servicio:Url"] = "http://127.0.0.1:0",
                ["Servicio:CarpetaDatos"] = carpetaDatos,
                ["Logging:LogLevel:Default"] = "Warning",
                // Pase lo que pase en la máquina, las pruebas no usan nunca la API real.
                ["ANTHROPIC_API_KEY"] = "",
            };
            foreach (var (clave, valor) in ajustes ?? new Dictionary<string, string?>())
            {
                configuracion[clave] = valor;
            }

            builder.Configuration.AddInMemoryCollection(configuracion);
            servicios?.Invoke(builder.Services);
        });

        await app.StartAsync();
        // Con puerto 0, Kestrel publica aquí el puerto real que le ha dado el sistema.
        var direccion = new Uri(app.Urls.First().TrimEnd('/') + "/");
        return new ServidorEnPrueba(app, direccion);
    }

    public async ValueTask DisposeAsync()
    {
        Cliente.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
    }
}
