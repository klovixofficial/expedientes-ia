using Expedientes.Contratos;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Expedientes.Mensajeria;

/// <summary>Dónde escucha un servicio y dónde guarda sus datos (sección <c>Servicio</c>).</summary>
public sealed class OpcionesServicio
{
    public const string Seccion = "Servicio";

    public string Nombre { get; set; } = "";

    /// <summary>URL de escucha. Con puerto 0, Kestrel elige uno libre (lo usan las pruebas).</summary>
    public string Url { get; set; } = "";

    /// <summary>Carpeta de datos, ya resuelta a ruta absoluta.</summary>
    public string CarpetaDatos { get; set; } = "";
}

/// <summary>Convenciones comunes a los cinco servicios: configuración, logging, JSON y salud.</summary>
public static class ConvencionesServicio
{
    /// <summary>
    /// Lee <c>Servicio:Url</c> y <c>Servicio:CarpetaDatos</c> (appsettings o variables
    /// <c>Servicio__Url</c>, <c>Servicio__CarpetaDatos</c>), configura Kestrel, el logging con
    /// ámbitos (para que el CorrelacionId salga en cada línea) y el JSON común.
    /// </summary>
    public static OpcionesServicio Aplicar(WebApplicationBuilder builder, string nombre, string urlPorDefecto)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var seccion = builder.Configuration.GetSection(OpcionesServicio.Seccion);
        var url = seccion["Url"] is { Length: > 0 } u ? u : urlPorDefecto;
        var carpeta = seccion["CarpetaDatos"] is { Length: > 0 } c ? c : Path.Combine("datos", nombre);
        var opciones = new OpcionesServicio
        {
            Nombre = nombre,
            Url = url,
            CarpetaDatos = Path.GetFullPath(carpeta, builder.Environment.ContentRootPath),
        };
        Directory.CreateDirectory(opciones.CarpetaDatos);

        builder.WebHost.UseUrls(opciones.Url);
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.IncludeScopes = true;
            o.SingleLine = true;
            o.UseUtcTimestamp = true;
            o.TimestampFormat = "HH:mm:ss.fff ";
        });

        builder.Services.ConfigureHttpJsonOptions(o => OpcionesJson.Aplicar(o.SerializerOptions));
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton(opciones);
        builder.Services.TryAddSingleton(TimeProvider.System);
        return opciones;
    }

    /// <summary>Registra el cliente del buzón (sección <c>Buzon:Url</c>) como publicador y lector.</summary>
    public static IServiceCollection AgregarClienteBuzon(this IServiceCollection services, IConfiguration configuracion)
    {
        var url = configuracion["Buzon:Url"] is { Length: > 0 } u ? u : "http://127.0.0.1:5100/";
        if (!url.EndsWith('/'))
        {
            url += "/";
        }

        services.AddHttpClient(ClienteBuzon.NombreCliente, c =>
        {
            c.BaseAddress = new Uri(url);
            c.Timeout = TimeSpan.FromSeconds(10);
        });
        services.TryAddSingleton<ClienteBuzon>();
        services.TryAddSingleton<IPublicadorEventos>(sp => sp.GetRequiredService<ClienteBuzon>());
        services.TryAddSingleton<ILectorEventos>(sp => sp.GetRequiredService<ClienteBuzon>());
        services.AddOptions<OpcionesConsumidor>().BindConfiguration(OpcionesConsumidor.Seccion);
        services.AddOptions<OpcionesRepetidor>().BindConfiguration(OpcionesRepetidor.Seccion);
        return services;
    }

    /// <summary>
    /// Registra un consumidor de <paramref name="tema"/> que entrega eventos <typeparamref name="T"/>
    /// a <typeparamref name="TManejador"/>. Su estado va en <c>&lt;CarpetaDatos&gt;/consumidores</c>.
    /// </summary>
    public static IServiceCollection AgregarConsumidor<T, TManejador>(this IServiceCollection services, string tema, string nombreConsumidor)
        where T : IEvento
        where TManejador : class, IManejadorEvento<T>
    {
        services.TryAddSingleton<TManejador>();
        services.AddSingleton<IHostedService>(sp => new ConsumidorEventos<T>(
            tema,
            nombreConsumidor,
            Path.Combine(sp.GetRequiredService<OpcionesServicio>().CarpetaDatos, "consumidores"),
            sp.GetRequiredService<TManejador>(),
            sp.GetRequiredService<ILectorEventos>(),
            sp.GetRequiredService<IPublicadorEventos>(),
            sp.GetRequiredService<IOptions<OpcionesConsumidor>>().Value,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ConsumidorEventos<T>>>()));
        return services;
    }

    /// <summary>Registra el almacén con bandeja de salida en <c>&lt;CarpetaDatos&gt;/estado.json</c> y su repetidor.</summary>
    public static IServiceCollection AgregarBandejaSalida<TEstado>(this IServiceCollection services)
        where TEstado : class, new()
    {
        services.AddSingleton(sp => new AlmacenConBandeja<TEstado>(
            Path.Combine(sp.GetRequiredService<OpcionesServicio>().CarpetaDatos, "estado.json")));
        services.AddSingleton<IHostedService>(sp => new RepetidorBandejaSalida<TEstado>(
            sp.GetRequiredService<AlmacenConBandeja<TEstado>>(),
            sp.GetRequiredService<IPublicadorEventos>(),
            sp.GetRequiredService<IOptions<OpcionesRepetidor>>().Value,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<RepetidorBandejaSalida<TEstado>>>()));
        return services;
    }

    /// <summary><c>GET /salud</c>: responde 200 con el nombre del servicio.</summary>
    public static IEndpointRouteBuilder MapearSalud(this IEndpointRouteBuilder app, string nombre)
    {
        app.MapGet("/salud", () => Results.Ok(new { servicio = nombre, estado = "ok" }));
        return app;
    }
}
