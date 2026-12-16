using Expedientes.Contratos;
using Expedientes.Mensajeria;
using Microsoft.AspNetCore.Mvc;

namespace Expedientes.Buzon;

/// <summary>
/// Broker propio, pequeño y durable. Guarda cada tema como un log JSONL de solo-añadir.
/// En producción se sustituiría por Kafka, RabbitMQ o un servicio gestionado.
/// </summary>
public static class ServicioBuzon
{
    public const string Nombre = "buzon";
    public const int MaxLote = 500;

    /// <summary>
    /// Construye la aplicación. <paramref name="personalizar"/> se aplica antes de registrar
    /// nada, para que las pruebas puedan cambiar la configuración (puerto 0, carpeta temporal).
    /// </summary>
    public static WebApplication Construir(string[] args, Action<WebApplicationBuilder>? personalizar = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        personalizar?.Invoke(builder);
        var opciones = ConvencionesServicio.Aplicar(builder, Nombre, "http://127.0.0.1:5100");

        builder.Services.AddSingleton(sp => new RegistroTemas(
            Path.Combine(opciones.CarpetaDatos, "temas"),
            sp.GetRequiredService<ILogger<RegistroTemas>>()));

        var app = builder.Build();

        // Se abre al arrancar (y no en la primera petición) para reconstruir los índices
        // y avisar de líneas cortadas cuanto antes.
        app.Services.GetRequiredService<RegistroTemas>();

        app.UseExceptionHandler();
        app.MapearSalud(Nombre);
        app.MapPost("/temas/{tema}/eventos", PublicarAsync);
        app.MapGet("/temas/{tema}/eventos", Leer);
        app.MapGet("/temas/{tema}/eventos/{id:guid}", (string tema, Guid id, RegistroTemas registro)
            => RegistroTemas.EsNombreValido(tema) && registro.BuscarPorId(tema, id) is { } evento
                ? Results.Ok(evento)
                : Results.NotFound());
        return app;
    }

    private static async Task<IResult> PublicarAsync(
        string tema, SobreEvento? sobre, RegistroTemas registro, ILogger<RegistroTemas> logger, CancellationToken ct)
    {
        // Ámbito de log con la correlación del evento: el buzón también deja rastro del recorrido.
        using var ambito = sobre is null
            ? null
            : logger.BeginScope("CorrelacionId={CorrelacionId} EventoId={EventoId} Tema={Tema}", sobre.CorrelacionId, sobre.Id, tema);
        var errores = new Dictionary<string, string[]>();
        if (!RegistroTemas.EsNombreValido(tema))
        {
            errores["tema"] = ["Solo minúsculas, cifras, punto, guion y guion bajo (máx. 100)."];
        }

        if (sobre is null)
        {
            errores["sobre"] = ["Falta el cuerpo."];
        }
        else
        {
            if (sobre.Id == Guid.Empty)
            {
                errores["id"] = ["El Id es obligatorio."];
            }

            if (string.IsNullOrWhiteSpace(sobre.Tipo))
            {
                errores["tipo"] = ["El tipo es obligatorio."];
            }

            if (sobre.Version < 1)
            {
                errores["version"] = ["La versión debe ser 1 o mayor."];
            }

            if (sobre.Datos.ValueKind is System.Text.Json.JsonValueKind.Undefined or System.Text.Json.JsonValueKind.Null)
            {
                errores["datos"] = ["Los datos son obligatorios."];
            }
        }

        if (errores.Count > 0)
        {
            return Results.ValidationProblem(errores);
        }

        var resultado = await registro.AnadirAsync(tema, sobre!, ct);
        return resultado.Duplicado
            ? Results.Ok(resultado)
            : Results.Created($"/temas/{tema}/eventos?desde={resultado.Offset}&max=1", resultado);
    }

    private static IResult Leer(string tema, RegistroTemas registro, [FromQuery] long desde = 0, [FromQuery] int max = 100)
    {
        if (!RegistroTemas.EsNombreValido(tema))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["tema"] = ["Nombre de tema no válido."] });
        }

        if (desde < 0 || max is < 1 or > MaxLote)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["consulta"] = [$"«desde» debe ser ≥ 0 y «max» estar entre 1 y {MaxLote}."],
            });
        }

        return Results.Ok(registro.Leer(tema, desde, max));
    }
}
