using Expedientes.Contratos;
using Expedientes.Mensajeria;
using Microsoft.Extensions.Options;

namespace Expedientes.Ingesta;

/// <summary>
/// API de entrada de documentos. Acepta el documento, lo guarda junto con su evento
/// <see cref="DocumentoRecibido"/> en la bandeja de salida y responde 202 sin esperar a la IA.
/// </summary>
public static class ServicioIngesta
{
    public const string Nombre = "ingesta";
    public const string CabeceraCorrelacion = "X-Correlacion-Id";

    public static WebApplication Construir(string[] args, Action<WebApplicationBuilder>? personalizar = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        personalizar?.Invoke(builder);
        ConvencionesServicio.Aplicar(builder, Nombre, "http://127.0.0.1:5101");

        // Tope duro del cuerpo, antes incluso de leerlo; el validador afina después por caracteres.
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 1024 * 1024);

        builder.Services.AddOptions<OpcionesIngesta>().BindConfiguration(OpcionesIngesta.Seccion);
        builder.Services.AgregarClienteBuzon(builder.Configuration);
        builder.Services.AgregarBandejaSalida<EstadoIngesta>();
        builder.Services.AgregarConsumidor<DocumentoClasificado, ProyeccionClasificados>(
            Temas.DocumentosClasificados, "ingesta-proyeccion-clasificados");
        builder.Services.AgregarConsumidor<ClasificacionFallida, ProyeccionFallidos>(
            Temas.DocumentosRecibidosFallidos, "ingesta-proyeccion-fallidos");
        builder.Services.AgregarConsumidor<MensajeFallido, ProyeccionMensajesFallidos>(
            Temas.DocumentosRecibidosFallidos, "ingesta-proyeccion-mensajes-fallidos");
        // Si no se pudo registrar una clasificación (o avisar de ella), el documento no puede quedarse
        // en «Recibido» para siempre: se marca fallido, salvo que ya tenga un estado final.
        builder.Services.AgregarConsumidor<MensajeFallido, ProyeccionMensajesFallidos>(
            Temas.DocumentosClasificadosFallidos, "ingesta-proyeccion-clasificados-fallidos");

        var app = builder.Build();
        app.UseExceptionHandler();
        app.Use(AmbitoCorrelacionAsync);
        app.MapearSalud(Nombre);
        app.MapPost("/documentos", RecibirAsync);
        app.MapGet("/documentos/{id:guid}", Consultar).WithName("ConsultarDocumento");
        return app;
    }

    /// <summary>
    /// Toma el CorrelacionId de la cabecera (o crea uno), lo devuelve en la respuesta y lo
    /// mete en el ámbito de log: todas las líneas de esta petición lo llevarán.
    /// </summary>
    private static async Task AmbitoCorrelacionAsync(HttpContext contexto, RequestDelegate siguiente)
    {
        var correlacion = Guid.TryParse(contexto.Request.Headers[CabeceraCorrelacion], out var recibido) && recibido != Guid.Empty
            ? recibido
            : Guid.CreateVersion7();
        contexto.Items[CabeceraCorrelacion] = correlacion;
        contexto.Response.Headers[CabeceraCorrelacion] = correlacion.ToString();

        var logger = contexto.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ServicioIngesta));
        using (logger.BeginScope("CorrelacionId={CorrelacionId}", correlacion))
        {
            await siguiente(contexto);
        }
    }

    private static async Task<IResult> RecibirAsync(
        PeticionDocumento? peticion,
        HttpContext contexto,
        AlmacenConBandeja<EstadoIngesta> almacen,
        IOptions<OpcionesIngesta> opciones,
        TimeProvider reloj,
        ILoggerFactory logs,
        CancellationToken ct)
    {
        var errores = ValidadorDocumento.Validar(peticion, opciones.Value);
        if (errores.Count > 0)
        {
            return Results.ValidationProblem(errores);
        }

        var correlacion = (Guid)contexto.Items[CabeceraCorrelacion]!;
        var id = Guid.CreateVersion7();
        var ahora = reloj.GetUtcNow();
        var nombre = peticion!.NombreFichero!.Trim();
        var texto = peticion.Texto!;
        var sobre = SobreEvento.Crear(new DocumentoRecibido(id, nombre, texto), correlacion, causacionId: null, reloj);

        // Estado + evento en una sola escritura: o quedan los dos, o ninguno.
        await almacen.ModificarAsync(estado =>
        {
            estado.Documentos[id] = new RegistroDocumento(id, nombre, texto, correlacion, EstadoDocumento.Recibido, ahora, ahora);
            return Cambio.ConEventos(new EventoPendiente(Temas.DocumentosRecibidos, sobre));
        }, ct);

        // El nombre del fichero puede llevar datos personales: solo en Debug.
        var logger = logs.CreateLogger(typeof(ServicioIngesta));
        logger.LogInformation("Documento {DocumentoId} ({Caracteres} caracteres) recibido", id, texto.Length);
        logger.LogDebug("Documento {DocumentoId}: fichero {NombreFichero}", id, nombre);
        return Results.Accepted($"/documentos/{id}", new RespuestaAlta(id, EstadoDocumento.Recibido, correlacion));
    }

    private static IResult Consultar(Guid id, AlmacenConBandeja<EstadoIngesta> almacen)
    {
        var registro = almacen.Consultar(e => e.Documentos.GetValueOrDefault(id));
        return registro is null ? Results.NotFound() : Results.Ok(VistaDocumento.Desde(registro));
    }
}
