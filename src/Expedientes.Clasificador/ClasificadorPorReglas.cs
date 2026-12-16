using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Expedientes.Contratos;

namespace Expedientes.Clasificador;

/// <summary>
/// Clasificador determinista y sin red: cuenta indicios por categoría, extrae campos con
/// expresiones regulares y usa las MISMAS herramientas que el agente (catálogo de clientes,
/// calendario de plazos, revisión humana), con reglas fijas en vez de un modelo.
/// Es el que se usa sin clave de API y en las pruebas.
/// </summary>
/// <remarks>
/// La confianza combina dos cosas: cuánto domina la categoría ganadora sobre la segunda y
/// cuántos indicios tiene (tres o más cuentan como «suficientes»). Un empate o un único indicio
/// dan una confianza baja, y eso es lo que manda el documento a revisión humana.
/// </remarks>
public sealed partial class ClasificadorPorReglas(ILogger<ClasificadorPorReglas>? logger = null) : IClasificadorDocumentos
{
    private const double ConfianzaSinIndicios = 0.3;
    private const string LetrasDni = "TRWAGMYFPDXBNJZSQVHLCKE";

    // Palabras clave ya normalizadas (minúsculas y sin tildes); se buscan como palabras completas.
    private static readonly (CategoriaDocumento Categoria, Regex[] Indicios, string[] Nombres)[] Reglas =
    [
        Regla(CategoriaDocumento.Factura, "factura", "base imponible", "iva", "total factura", "importe total", "vencimiento"),
        Regla(CategoriaDocumento.Nomina, "nomina", "salario base", "devengos", "deducciones", "liquido a percibir", "retencion irpf"),
        Regla(CategoriaDocumento.NotificacionHacienda, "agencia tributaria", "aeat", "hacienda", "requerimiento", "liquidacion provisional", "modelo 303"),
        Regla(CategoriaDocumento.NotificacionSeguridadSocial, "seguridad social", "tgss", "tesoreria general", "cotizacion", "reclamacion de deuda", "providencia de apremio"),
        Regla(CategoriaDocumento.Contrato, "contrato", "clausula", "las partes", "reunidos", "arrendamiento", "firman"),
    ];

    public string Nombre => "reglas";

    public Task<ResultadoClasificacion> ClasificarAsync(DocumentoAClasificar documento, CancellationToken ct)
        => Task.FromResult(Clasificar(documento, logger));

    /// <summary>Atajo para pruebas: documento recibido en una fecha fija.</summary>
    public static ResultadoClasificacion Clasificar(string nombreFichero, string texto)
        => Clasificar(new DocumentoAClasificar(nombreFichero, texto, new DateOnly(2026, 12, 16)));

    /// <summary>Clasificación determinista: misma entrada, misma salida (herramientas incluidas).</summary>
    public static ResultadoClasificacion Clasificar(DocumentoAClasificar documento, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(documento);
        var resultado = ClasificarSinHerramientas(documento.NombreFichero, documento.Texto);
        var sesion = new SesionHerramientas(documento, maxLlamadas: 5, logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        UsarHerramientas(sesion, resultado, Normalizar(documento.Texto));
        return sesion.Cerrar(resultado);
    }

    /// <summary>
    /// Las decisiones que en el agente toma el modelo, aquí con reglas fijas: si hay NIF, se busca
    /// el cliente; si es una notificación con fecha, se pide el plazo. Las revisiones forzadas
    /// (ningún cliente, varios, plazo incoherente) las decide <see cref="SesionHerramientas.Cerrar"/>, igual que con el agente.
    /// </summary>
    private static void UsarHerramientas(SesionHerramientas sesion, ResultadoClasificacion resultado, string normalizado)
    {
        if (resultado.Campos.Nif is { } nif)
        {
            sesion.Ejecutar(SesionHerramientas.BuscarCliente, new { nif });
        }

        if (resultado.Categoria is CategoriaDocumento.NotificacionHacienda or CategoriaDocumento.NotificacionSeguridadSocial
            && resultado.Campos.Fecha is { } fecha
            && Tramite(normalizado) is { } tramite)
        {
            sesion.Ejecutar(SesionHerramientas.ConsultarPlazo, new
            {
                tramite,
                fecha_notificacion = fecha.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            });
        }
    }

    /// <summary>El trámite más específico que se reconoce en el texto.</summary>
    internal static string? Tramite(string normalizado) =>
        normalizado.Contains("reclamacion de deuda", StringComparison.Ordinal) ? "reclamacion_deuda_tgss"
        : normalizado.Contains("providencia de apremio", StringComparison.Ordinal) ? "providencia_apremio"
        : normalizado.Contains("requerimiento", StringComparison.Ordinal) ? "requerimiento_hacienda"
        : normalizado.Contains("liquidacion provisional", StringComparison.Ordinal) ? "liquidacion_provisional"
        : normalizado.Contains("modelo 303", StringComparison.Ordinal) ? "modelo_303"
        : null;

    private static ResultadoClasificacion ClasificarSinHerramientas(string nombreFichero, string texto)
    {
        ArgumentNullException.ThrowIfNull(texto);
        var normalizado = Normalizar($"{nombreFichero}\n{texto}");
        var campos = ExtraerCampos(texto, normalizado);

        var puntuaciones = Reglas
            .Select(r => (r.Categoria, Aciertos: r.Nombres.Where((_, i) => r.Indicios[i].IsMatch(normalizado)).ToArray()))
            .OrderByDescending(p => p.Aciertos.Length)
            .ToArray();

        var (categoria, aciertos) = puntuaciones[0];
        if (aciertos.Length == 0)
        {
            return new ResultadoClasificacion(CategoriaDocumento.Otro, ConfianzaSinIndicios, campos, "Ninguna regla reconoce el documento.");
        }

        var segunda = puntuaciones[1];
        double mejor = aciertos.Length;
        double rival = segunda.Aciertos.Length;
        var dominancia = mejor / (mejor + rival);
        var cobertura = Math.Min(1.0, mejor / 3.0);
        var confianza = Math.Round(ConfianzaSinIndicios + (0.65 * dominancia * cobertura), 2);

        var motivo = $"Reglas: {Indicios(aciertos.Length)} de {categoria} ({string.Join(", ", aciertos)})";
        if (rival > 0)
        {
            motivo += $"; también {Indicios(segunda.Aciertos.Length)} de {segunda.Categoria} ({string.Join(", ", segunda.Aciertos)})";
        }

        return new ResultadoClasificacion(categoria, confianza, campos, motivo + ".");
    }

    private static string Indicios(int cantidad) => cantidad == 1 ? "1 indicio" : $"{cantidad} indicios";

    /// <summary>Minúsculas y sin tildes, para comparar sin depender de cómo se escribió.</summary>
    internal static string Normalizar(string texto)
    {
        var descompuesto = texto.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var resultado = new StringBuilder(descompuesto.Length);
        foreach (var c in descompuesto)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                resultado.Append(c);
            }
        }

        return resultado.ToString().Normalize(NormalizationForm.FormC);
    }

    internal static CamposExtraidos ExtraerCampos(string texto, string normalizado)
        => new(ExtraerNif(texto), ExtraerImporte(normalizado), ExtraerFecha(texto), ExtraerOrganismo(normalizado));

    private static string? ExtraerNif(string texto)
    {
        foreach (Match m in Nif().Matches(texto.ToUpperInvariant()))
        {
            if (NifEsCoherente(m.Value))
            {
                return m.Value;
            }
        }

        return null;
    }

    /// <summary>Comprueba la letra de control de DNI y NIE. Los CIF se aceptan por formato.</summary>
    internal static bool NifEsCoherente(string nif)
    {
        var numero = nif[0] switch
        {
            'X' => "0" + nif[1..8],
            'Y' => "1" + nif[1..8],
            'Z' => "2" + nif[1..8],
            >= '0' and <= '9' => nif[..8],
            _ => null,
        };

        return numero is null || LetrasDni[int.Parse(numero, CultureInfo.InvariantCulture) % 23] == nif[8];
    }

    private static decimal? ExtraerImporte(string normalizado)
    {
        var m = ImporteConEtiqueta().Match(normalizado);
        if (!m.Success)
        {
            m = ImporteSuelto().Match(normalizado);
        }

        if (!m.Success)
        {
            return null;
        }

        // Formato español: punto de miles, coma decimal.
        var cifra = m.Groups["cifra"].Value.Replace(".", "", StringComparison.Ordinal).Replace(',', '.');
        return decimal.TryParse(cifra, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var importe) ? importe : null;
    }

    private static DateOnly? ExtraerFecha(string texto)
    {
        foreach (Match m in Fecha().Matches(texto))
        {
            if (DateOnly.TryParseExact(m.Value, ["d/M/yyyy", "dd/MM/yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var fecha))
            {
                return fecha;
            }
        }

        return null;
    }

    private static string? ExtraerOrganismo(string normalizado)
    {
        if (normalizado.Contains("tesoreria general", StringComparison.Ordinal) || Palabra("tgss").IsMatch(normalizado))
        {
            return "Tesorería General de la Seguridad Social";
        }

        if (normalizado.Contains("seguridad social", StringComparison.Ordinal))
        {
            return "Seguridad Social";
        }

        if (normalizado.Contains("agencia tributaria", StringComparison.Ordinal) || Palabra("aeat").IsMatch(normalizado))
        {
            return "Agencia Tributaria";
        }

        return null;
    }

    private static (CategoriaDocumento, Regex[], string[]) Regla(CategoriaDocumento categoria, params string[] indicios)
        => (categoria, indicios.Select(Palabra).ToArray(), indicios);

    private static Regex Palabra(string indicio)
        => new($@"\b{Regex.Escape(indicio)}\b", RegexOptions.CultureInvariant);

    [GeneratedRegex(@"\b(?:\d{8}[A-Z]|[XYZ]\d{7}[A-Z]|[ABCDEFGHJNPQRSUVW]\d{7}[0-9A-J])\b", RegexOptions.CultureInvariant)]
    private static partial Regex Nif();

    [GeneratedRegex(@"(?:total|liquido a percibir|importe)[^\d\n]{0,40}(?<cifra>\d{1,3}(?:\.\d{3})+,\d{2}|\d+,\d{2})\s*(?:€|eur)", RegexOptions.CultureInvariant)]
    private static partial Regex ImporteConEtiqueta();

    [GeneratedRegex(@"(?<cifra>\d{1,3}(?:\.\d{3})+,\d{2}|\d+,\d{2})\s*(?:€|eur)", RegexOptions.CultureInvariant)]
    private static partial Regex ImporteSuelto();

    [GeneratedRegex(@"\b(?:\d{1,2}/\d{1,2}/\d{4}|\d{4}-\d{2}-\d{2})\b", RegexOptions.CultureInvariant)]
    private static partial Regex Fecha();
}
