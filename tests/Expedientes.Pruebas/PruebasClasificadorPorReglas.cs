using Expedientes.Clasificador;
using Expedientes.Contratos;

namespace Expedientes.Pruebas;

/// <summary>Documentos de ejemplo. Todos los datos son ficticios.</summary>
public static class Ejemplos
{
    public const string FacturaClara = """
        FACTURA n.º F-2026-0001
        Emisor: Empresa Ficticia de Ejemplo S.L. — CIF B00000000
        Fecha de emisión: 15/11/2026
        Concepto: servicios de ejemplo
        Base imponible: 1.000,00 €
        IVA (21 %): 210,00 €
        Total factura: 1.210,00 €
        Vencimiento: 15/12/2026
        """;

    public const string NominaClara = """
        NÓMINA — noviembre de 2026
        Trabajador: Persona Ficticia de Ejemplo, DNI 12345678Z
        Salario base: 1.500,00 €
        Devengos: horas extraordinarias de ejemplo
        Deducciones: retención IRPF y cotizaciones
        Líquido a percibir: 1.234,56 €
        """;

    public const string HaciendaClara = """
        AGENCIA TRIBUTARIA
        Requerimiento de información relativo al modelo 303 del tercer trimestre.
        Se ha iniciado un procedimiento que puede dar lugar a una liquidación provisional.
        Destinatario ficticio: NIF 12345678Z. Fecha: 02/12/2026.
        """;

    public const string SeguridadSocialClara = """
        TESORERÍA GENERAL DE LA SEGURIDAD SOCIAL (TGSS)
        Reclamación de deuda por cotización del mes de octubre.
        De no abonarse, se dictará providencia de apremio.
        Importe pendiente: 845,30 €
        Fecha de notificación: 02/12/2026
        """;

    public const string ContratoClaro = """
        CONTRATO DE ARRENDAMIENTO DE LOCAL (EJEMPLO FICTICIO)
        REUNIDOS, de una parte la arrendadora y de otra la arrendataria, ambas ficticias,
        las partes acuerdan las siguientes cláusulas.
        Cláusula primera: objeto. Y en prueba de conformidad, firman el presente documento.
        """;

    public const string Ambiguo = "Escrito relativo al contrato y a la cotización del trimestre.";
}

public sealed class PruebasClasificadorPorReglas
{
    public static TheoryData<string, CategoriaDocumento> CasosClaros => new()
    {
        { Ejemplos.FacturaClara, CategoriaDocumento.Factura },
        { Ejemplos.NominaClara, CategoriaDocumento.Nomina },
        { Ejemplos.HaciendaClara, CategoriaDocumento.NotificacionHacienda },
        { Ejemplos.SeguridadSocialClara, CategoriaDocumento.NotificacionSeguridadSocial },
        { Ejemplos.ContratoClaro, CategoriaDocumento.Contrato },
    };

    [Theory]
    [MemberData(nameof(CasosClaros))]
    public void Clasifica_los_casos_tipicos_con_confianza_alta(string texto, CategoriaDocumento esperada)
    {
        var resultado = ClasificadorPorReglas.Clasificar("documento.txt", texto);

        Assert.Equal(esperada, resultado.Categoria);
        Assert.True(resultado.Confianza >= 0.75, $"Confianza {resultado.Confianza} para {esperada}: {resultado.Motivo}");
    }

    [Fact]
    public void Un_documento_ambiguo_da_confianza_baja()
    {
        var resultado = ClasificadorPorReglas.Clasificar("escrito.txt", Ejemplos.Ambiguo);

        Assert.True(resultado.Confianza < 0.75, $"Confianza {resultado.Confianza}: {resultado.Motivo}");
        Assert.Contains("también", resultado.Motivo, StringComparison.Ordinal);
    }

    [Fact]
    public void Sin_indicios_es_Otro_con_confianza_minima()
    {
        var resultado = ClasificadorPorReglas.Clasificar("nota.txt", "Recordatorio: comprar café para la oficina.");

        Assert.Equal(CategoriaDocumento.Otro, resultado.Categoria);
        Assert.Equal(0.3, resultado.Confianza);
    }

    [Fact]
    public void Extrae_los_campos_de_una_factura()
    {
        var campos = ClasificadorPorReglas.Clasificar("f.txt", Ejemplos.FacturaClara).Campos;

        Assert.Equal(new CamposExtraidos("B00000000", 1210.00m, new DateOnly(2026, 11, 15), null), campos);
        Assert.Equal(new DateOnly(2026, 12, 2), ClasificadorPorReglas.Clasificar("s.txt", Ejemplos.SeguridadSocialClara).Campos.Fecha);
    }

    [Fact]
    public void Extrae_el_liquido_de_una_nomina_y_el_organismo_de_una_notificacion()
    {
        Assert.Equal(1234.56m, ClasificadorPorReglas.Clasificar("n.txt", Ejemplos.NominaClara).Campos.Importe);
        Assert.Equal("12345678Z", ClasificadorPorReglas.Clasificar("n.txt", Ejemplos.NominaClara).Campos.Nif);
        Assert.Equal("Agencia Tributaria", ClasificadorPorReglas.Clasificar("h.txt", Ejemplos.HaciendaClara).Campos.Organismo);
        Assert.Equal("Tesorería General de la Seguridad Social",
            ClasificadorPorReglas.Clasificar("s.txt", Ejemplos.SeguridadSocialClara).Campos.Organismo);
    }

    [Theory]
    [InlineData("12345678Z", true)]
    [InlineData("12345678A", false)]
    [InlineData("X1234567L", true)]
    [InlineData("B00000000", true)]
    public void Comprueba_la_letra_de_control_de_DNI_y_NIE(string nif, bool coherente)
        => Assert.Equal(coherente, ClasificadorPorReglas.NifEsCoherente(nif));

    [Fact]
    public void No_extrae_un_DNI_con_la_letra_mal()
        => Assert.Null(ClasificadorPorReglas.Clasificar("x.txt", "DNI 12345678A").Campos.Nif);

    [Fact]
    public void Es_determinista()
        => Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(ClasificadorPorReglas.Clasificar("a.txt", Ejemplos.FacturaClara)),
            System.Text.Json.JsonSerializer.Serialize(ClasificadorPorReglas.Clasificar("a.txt", Ejemplos.FacturaClara)));

    [Fact]
    public void Usa_la_herramienta_de_catalogo_para_el_cliente()
    {
        var resultado = ClasificadorPorReglas.Clasificar("f.txt", Ejemplos.FacturaClara);

        Assert.Equal(new ClienteAsesoria("C-001", "Empresa Ficticia de Ejemplo S.L.", "B00000000"), resultado.Cliente);
        Assert.Equal(SesionHerramientas.BuscarCliente, Assert.Single(resultado.Traza!).Herramienta);
        Assert.Null(resultado.RevisionSolicitada);
    }

    [Fact]
    public void Usa_la_herramienta_de_plazos_en_las_notificaciones_con_fecha()
    {
        var seguridadSocial = ClasificadorPorReglas.Clasificar("s.txt", Ejemplos.SeguridadSocialClara);
        var hacienda = ClasificadorPorReglas.Clasificar("h.txt", Ejemplos.HaciendaClara);

        Assert.Equal(new DateOnly(2027, 1, 1), seguridadSocial.FechaLimite);
        Assert.Equal(new DateOnly(2026, 12, 12), hacienda.FechaLimite);
        Assert.Contains(hacienda.Traza!, p => p.Herramienta == SesionHerramientas.ConsultarPlazo && p.Argumentos.Contains("requerimiento_hacienda", StringComparison.Ordinal));
    }

    [Fact]
    public void Si_el_NIF_no_esta_en_el_catalogo_pide_revision_humana()
    {
        var resultado = ClasificadorPorReglas.Clasificar("f.txt", Ejemplos.FacturaClara.Replace("B00000000", "A00000000", StringComparison.Ordinal));

        Assert.Null(resultado.Cliente);
        Assert.Contains("A00000000", resultado.RevisionSolicitada, StringComparison.Ordinal);
        Assert.Equal([SesionHerramientas.BuscarCliente, SesionHerramientas.PedirRevision], resultado.Traza!.Select(p => p.Herramienta));
    }
}
