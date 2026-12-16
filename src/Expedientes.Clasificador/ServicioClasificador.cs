using Expedientes.Contratos;
using Expedientes.Mensajeria;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Expedientes.Clasificador;

/// <summary>
/// Consume <c>documentos.recibidos</c>, clasifica cada documento y publica el resultado.
/// Usa el agente con Claude solo si existe <c>ANTHROPIC_API_KEY</c>; si no, el clasificador por reglas
/// (que usa las mismas herramientas, sin modelo).
/// </summary>
public static class ServicioClasificador
{
    public const string Nombre = "clasificador";
    public const string VariableClave = "ANTHROPIC_API_KEY";

    public static WebApplication Construir(string[] args, Action<WebApplicationBuilder>? personalizar = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        personalizar?.Invoke(builder);
        ConvencionesServicio.Aplicar(builder, Nombre, "http://127.0.0.1:5102");

        builder.Services.AddOptions<OpcionesClasificador>().BindConfiguration(OpcionesClasificador.Seccion);
        builder.Services.AgregarClienteBuzon(builder.Configuration);
        RegistrarClasificador(builder);
        builder.Services.AgregarConsumidor<DocumentoRecibido, ManejadorDocumentoRecibido>(
            Temas.DocumentosRecibidos, "clasificador-documentos-recibidos");

        var app = builder.Build();
        var clasificador = app.Services.GetRequiredService<IClasificadorDocumentos>();
        app.Logger.LogInformation("Clasificador activo: {Clasificador}", clasificador.Nombre);

        app.UseExceptionHandler();
        app.MapearSalud(Nombre);
        return app;
    }

    /// <summary>
    /// Elige la implementación. Con <c>TryAdd</c>: si quien construye (una prueba) ya registró
    /// una, se respeta. La clave se lee de la configuración (variables de entorno incluidas)
    /// y no se escribe nunca en el log.
    /// </summary>
    private static void RegistrarClasificador(WebApplicationBuilder builder)
    {
        var clave = builder.Configuration[VariableClave];
        if (string.IsNullOrWhiteSpace(clave))
        {
            builder.Services.TryAddSingleton<IClasificadorDocumentos, ClasificadorPorReglas>();
            return;
        }

        builder.Services.AddOptions<OpcionesClaude>().BindConfiguration(OpcionesClaude.Seccion);

        // Coherencia de tiempos al arrancar: mejor no arrancar que descubrirlo con la cola parada.
        var opcionesClaude = builder.Configuration.GetSection(OpcionesClaude.Seccion).Get<OpcionesClaude>() ?? new OpcionesClaude();
        var opcionesConsumidor = builder.Configuration.GetSection(OpcionesConsumidor.Seccion).Get<OpcionesConsumidor>() ?? new OpcionesConsumidor();
        if (opcionesClaude.ComprobarPresupuesto(opcionesConsumidor.PresupuestoPorMensaje) is { } problema)
        {
            throw new InvalidOperationException(problema);
        }

        // Sin tiempo máximo en el HttpClient: lo controla el clasificador en cada llamada.
        builder.Services.AddHttpClient(AgenteClaude.NombreCliente, c => c.Timeout = Timeout.InfiniteTimeSpan);
        builder.Services.TryAddSingleton<IClasificadorDocumentos>(sp => new AgenteClaude(
            sp.GetRequiredService<IHttpClientFactory>(),
            clave,
            sp.GetRequiredService<IOptions<OpcionesClaude>>().Value,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AgenteClaude>>()));
    }
}
