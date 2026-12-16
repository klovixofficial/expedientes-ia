using Expedientes.Contratos;
using Expedientes.Mensajeria;
using Expedientes.Pruebas.Infraestructura;
using Microsoft.Extensions.Logging.Abstractions;

namespace Expedientes.Pruebas;

public sealed class PruebasBandejaSalida : IDisposable
{
    private readonly CarpetaTemporal _carpeta = new();

    public void Dispose() => _carpeta.Dispose();

    public sealed class EstadoDePrueba
    {
        public List<string> Valores { get; init; } = [];
    }

    [Fact]
    public async Task Con_el_broker_caido_no_se_pierde_el_evento_y_se_envia_al_volver()
    {
        var ruta = _carpeta.Sub("estado.json");
        var buzon = new BuzonEnMemoria { Caido = true };
        var sobre = PruebasBuzon.NuevoSobre("bandeja");
        using var almacen = new AlmacenConBandeja<EstadoDePrueba>(ruta);

        await almacen.ModificarAsync(estado =>
        {
            estado.Valores.Add("doc-1");
            return Cambio.ConEventos(new EventoPendiente("pruebas.bandeja", sobre));
        }, CancellationToken.None);

        // Estado y evento están en disco juntos: un proceso nuevo los vería aunque este muriera ahora.
        using (var releido = new AlmacenConBandeja<EstadoDePrueba>(ruta))
        {
            Assert.Equal(["doc-1"], releido.Consultar(e => e.Valores));
            Assert.Equal(sobre.Id, Assert.Single(releido.Pendientes).Sobre.Id);
        }

        var repetidor = new RepetidorBandejaSalida<EstadoDePrueba>(
            almacen,
            buzon,
            new OpcionesRepetidor
            {
                IntervaloRevision = TimeSpan.FromMilliseconds(50),
                EsperaBase = TimeSpan.FromMilliseconds(5),
                EsperaMaxima = TimeSpan.FromMilliseconds(30),
            },
            TimeProvider.System,
            NullLogger<RepetidorBandejaSalida<EstadoDePrueba>>.Instance);
        await repetidor.StartAsync(CancellationToken.None);

        await Esperar.HastaQueAsync(() => buzon.IntentosFallidos >= 3, "intentar publicar con el buzón caído");
        Assert.Single(almacen.Pendientes);
        Assert.Empty(buzon.Eventos("pruebas.bandeja"));

        buzon.Caido = false;
        await Esperar.HastaQueAsync(() => almacen.Pendientes.Count == 0, "vaciar la bandeja al volver el buzón");
        await repetidor.StopAsync(CancellationToken.None);

        Assert.Equal(sobre.Id, Assert.Single(buzon.Eventos("pruebas.bandeja")).Id);
        using var final = new AlmacenConBandeja<EstadoDePrueba>(ruta);
        Assert.Empty(final.Pendientes);
        Assert.Equal(["doc-1"], final.Consultar(e => e.Valores));
    }

    [Fact]
    public async Task Si_el_cambio_lanza_no_se_guarda_nada()
    {
        var ruta = _carpeta.Sub("estado.json");
        using var almacen = new AlmacenConBandeja<EstadoDePrueba>(ruta);

        await Assert.ThrowsAsync<InvalidOperationException>(() => almacen.ModificarAsync(estado =>
        {
            estado.Valores.Add("a medias");
            throw new InvalidOperationException("fallo a mitad del cambio");
        }, CancellationToken.None));

        Assert.Empty(almacen.Consultar(e => e.Valores));
        Assert.Empty(almacen.Pendientes);
        Assert.False(File.Exists(ruta));
    }
}

public sealed class PruebasUtilidades
{
    [Fact]
    public void La_espera_crece_exponencialmente_con_tope_y_azar_acotado()
    {
        var baseEspera = TimeSpan.FromMilliseconds(100);
        var maxima = TimeSpan.FromSeconds(1);

        Assert.Equal(TimeSpan.FromMilliseconds(50), EsperaReintento.Calcular(1, baseEspera, maxima, 0));
        Assert.Equal(TimeSpan.FromMilliseconds(200), EsperaReintento.Calcular(3, baseEspera, maxima, 0));
        Assert.Equal(TimeSpan.FromMilliseconds(375), EsperaReintento.Calcular(3, baseEspera, maxima, 0.875));
        Assert.Equal(TimeSpan.FromMilliseconds(500), EsperaReintento.Calcular(20, baseEspera, maxima, 0));
        Assert.True(EsperaReintento.Calcular(200, baseEspera, maxima, 0.999) <= maxima);
    }

    [Fact]
    public void El_Id_determinista_es_estable_y_distinto_por_proposito()
    {
        var origen = Guid.NewGuid();

        Assert.Equal(IdDeterminista.Desde(origen, "clasificado"), IdDeterminista.Desde(origen, "clasificado"));
        Assert.NotEqual(IdDeterminista.Desde(origen, "clasificado"), IdDeterminista.Desde(origen, "fallido"));
        Assert.Equal(8, IdDeterminista.Desde(origen, "x").Version);
    }

    [Fact]
    public void El_sobre_rechaza_leer_un_tipo_distinto()
    {
        var sobre = PruebasBuzon.NuevoSobre("x");

        Assert.True(sobre.Es<DocumentoRecibido>());
        Assert.Throws<InvalidOperationException>(() => sobre.LeerDatos<DocumentoClasificado>());
    }
}
