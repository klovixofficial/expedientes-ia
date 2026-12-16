using System.Net;
using System.Net.Http.Json;
using Expedientes.Avisos;
using Expedientes.Clasificador;
using Expedientes.Contratos;
using Expedientes.Ingesta;
using Expedientes.Pruebas.Infraestructura;

namespace Expedientes.Pruebas;

/// <summary>
/// Recorridos completos: ingesta → buzón → clasificador → buzón → proyección y avisos.
/// Los cuatro procesos van por HTTP real en Kestrel; no se usa la API de Anthropic.
/// </summary>
public sealed class PruebasExtremoAExtremo
{
    [Fact]
    public async Task Un_documento_claro_acaba_Clasificado()
    {
        await using var sistema = await SistemaEnProceso.ArrancarAsync();

        var (alta, ubicacion) = await sistema.EnviarAsync("factura-ejemplo.txt", Ejemplos.FacturaClara);
        var documento = await sistema.EsperarEstadoAsync(alta.Id, EstadoDocumento.Clasificado);

        Assert.Equal($"/documentos/{alta.Id}", ubicacion.OriginalString);
        Assert.Equal(CategoriaDocumento.Factura, documento.Categoria);
        Assert.Equal(1210.00m, documento.Campos?.Importe);
        Assert.Equal("C-001", documento.Cliente?.Codigo);
        Assert.Equal(SesionHerramientas.BuscarCliente, Assert.Single(documento.Traza!).Herramienta);
        Assert.Equal(alta.CorrelacionId, documento.CorrelacionId);
    }

    [Fact]
    public async Task Un_documento_ambiguo_queda_en_revision_humana_y_genera_aviso_con_su_correlacion()
    {
        await using var sistema = await SistemaEnProceso.ArrancarAsync();
        var correlacion = Guid.NewGuid();

        var (alta, _) = await sistema.EnviarAsync("escrito.txt", Ejemplos.Ambiguo, correlacion);
        var documento = await sistema.EsperarEstadoAsync(alta.Id, EstadoDocumento.EnRevisionHumana);
        var aviso = await sistema.EsperarAvisoAsync(alta.Id);

        Assert.True(documento.Confianza < 0.75);
        Assert.Equal(TipoAviso.RevisionHumana, aviso.Tipo);
        Assert.StartsWith("Confianza 0,41 por debajo del umbral 0,75", aviso.Motivo, StringComparison.Ordinal);
        // El CorrelacionId de la cabecera ha cruzado los cuatro servicios.
        Assert.Equal(correlacion, alta.CorrelacionId);
        Assert.Equal(correlacion, aviso.CorrelacionId);
    }

    [Fact]
    public async Task Con_un_clasificador_que_siempre_falla_acaba_Fallido_y_genera_aviso()
    {
        var clasificador = new ClasificadorQueSiempreFalla();
        await using var sistema = await SistemaEnProceso.ArrancarAsync(clasificador);

        var (alta, _) = await sistema.EnviarAsync("factura-ejemplo.txt", Ejemplos.FacturaClara);
        var documento = await sistema.EsperarEstadoAsync(alta.Id, EstadoDocumento.Fallido);
        var aviso = await sistema.EsperarAvisoAsync(alta.Id);

        Assert.Contains("Fallo simulado", documento.Motivo, StringComparison.Ordinal);
        Assert.Equal(TipoAviso.ClasificacionFallida, aviso.Tipo);
        Assert.Equal(3, clasificador.Llamadas);
    }

    [Fact]
    public async Task Un_MensajeFallido_generico_llega_a_la_proyeccion_y_a_los_avisos()
    {
        // El clasificador no termina nunca: el documento se queda en Recibido hasta que llega el fallo.
        await using var sistema = await SistemaEnProceso.ArrancarAsync(new ClasificadorBloqueado());
        var (alta, _) = await sistema.EnviarAsync("factura-ejemplo.txt", Ejemplos.FacturaClara);

        var original = SobreEvento.Crear(
            new DocumentoRecibido(alta.Id, "factura-ejemplo.txt", "texto"), alta.CorrelacionId, null, TimeProvider.System)
            with { Version = 2 };
        var fallido = SobreEvento.Crear(
            new MensajeFallido(original, "Versión no soportada: DocumentoRecibido v2", 0), alta.CorrelacionId, original.Id, TimeProvider.System);
        await sistema.PublicarEnBuzonAsync(Temas.DocumentosRecibidosFallidos, fallido);

        var documento = await sistema.EsperarEstadoAsync(alta.Id, EstadoDocumento.Fallido);
        var aviso = await sistema.EsperarAvisoAsync(alta.Id);

        Assert.Contains("Versión no soportada", documento.Motivo, StringComparison.Ordinal);
        Assert.Equal(TipoAviso.MensajeFallido, aviso.Tipo);
        Assert.Equal(alta.CorrelacionId, aviso.CorrelacionId);
    }

    [Fact]
    public async Task Un_fallo_en_la_cola_de_clasificados_avisa_y_marca_el_documento()
    {
        await using var sistema = await SistemaEnProceso.ArrancarAsync(new ClasificadorBloqueado());
        var (alta, _) = await sistema.EnviarAsync("factura-ejemplo.txt", Ejemplos.FacturaClara);

        // Como si la proyección no hubiera podido registrar la clasificación de este documento.
        var clasificado = SobreEvento.Crear(
            new DocumentoClasificado(alta.Id, CategoriaDocumento.Factura, 0.9, CamposExtraidos.Vacios, "m", false, "reglas"),
            alta.CorrelacionId, null, TimeProvider.System);
        var fallido = SobreEvento.Crear(
            new MensajeFallido(clasificado, "InvalidOperationException: disco lleno (simulado)", 3), alta.CorrelacionId, clasificado.Id, TimeProvider.System);
        await sistema.PublicarEnBuzonAsync(Temas.DocumentosClasificadosFallidos, fallido);

        var documento = await sistema.EsperarEstadoAsync(alta.Id, EstadoDocumento.Fallido);
        var aviso = await sistema.EsperarAvisoAsync(alta.Id);

        Assert.Contains("disco lleno", documento.Motivo, StringComparison.Ordinal);
        Assert.Equal(TipoAviso.MensajeFallido, aviso.Tipo);
    }

    [Theory]
    [InlineData("", "factura.txt", "texto")]
    [InlineData("   ", "factura.txt", "texto")]
    [InlineData("Factura", "", "nombreFichero")]
    [InlineData("Factura", "../../secreto.txt", "nombreFichero")]
    [InlineData("Factura", "carpeta\\factura.txt", "nombreFichero")]
    public async Task La_ingesta_valida_la_entrada(string texto, string nombre, string campoConError)
    {
        await using var sistema = await SistemaEnProceso.ArrancarAsync();

        using var respuesta = await sistema.Ingesta.Cliente.PostAsJsonAsync(
            "documentos", new PeticionDocumento(nombre, texto), OpcionesJson.Predeterminadas);
        var cuerpo = await respuesta.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, respuesta.StatusCode);
        Assert.Contains(campoConError, cuerpo, StringComparison.Ordinal);
    }

    [Fact]
    public async Task La_ingesta_rechaza_un_texto_demasiado_largo_y_da_404_a_lo_desconocido()
    {
        await using var sistema = await SistemaEnProceso.ArrancarAsync();

        using var largo = await sistema.Ingesta.Cliente.PostAsJsonAsync(
            "documentos", new PeticionDocumento("largo.txt", new string('a', 100_001)), OpcionesJson.Predeterminadas);
        using var desconocido = await sistema.Ingesta.Cliente.GetAsync($"documentos/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.BadRequest, largo.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, desconocido.StatusCode);
    }
}
