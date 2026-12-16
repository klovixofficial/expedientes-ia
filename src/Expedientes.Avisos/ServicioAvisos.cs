using Expedientes.Contratos;
using Expedientes.Mensajeria;

namespace Expedientes.Avisos;

/// <summary>
/// Escucha lo que necesita a una persona —revisiones humanas y clasificaciones fallidas— y
/// lo deja como aviso estructurado en el log y en <c>avisos.jsonl</c>.
/// </summary>
public static class ServicioAvisos
{
    public const string Nombre = "avisos";

    public static WebApplication Construir(string[] args, Action<WebApplicationBuilder>? personalizar = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        personalizar?.Invoke(builder);
        ConvencionesServicio.Aplicar(builder, Nombre, "http://127.0.0.1:5103");

        builder.Services.AgregarClienteBuzon(builder.Configuration);
        builder.Services.AddSingleton<RegistroAvisos>();
        builder.Services.AgregarConsumidor<DocumentoClasificado, AvisoRevisionHumana>(
            Temas.DocumentosClasificados, "avisos-revision-humana");
        builder.Services.AgregarConsumidor<ClasificacionFallida, AvisoClasificacionFallida>(
            Temas.DocumentosRecibidosFallidos, "avisos-clasificacion-fallida");
        // Todas las colas de fallidos del sistema: ningún fallo se queda sin que alguien lo vea.
        foreach (var cola in Temas.ColasDeFallidos)
        {
            builder.Services.AgregarConsumidor<MensajeFallido, AvisoMensajeFallido>(cola, $"avisos-mensaje-fallido-{cola}");
        }

        var app = builder.Build();
        app.UseExceptionHandler();
        app.MapearSalud(Nombre);
        app.MapGet("/avisos", async (RegistroAvisos registro, CancellationToken ct) => Results.Ok(await registro.LeerAsync(ct)));
        return app;
    }
}
