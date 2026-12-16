using Expedientes.Avisos;
using Expedientes.Mensajeria;
using Expedientes.Pruebas.Infraestructura;
using Microsoft.Extensions.Logging;

namespace Expedientes.Pruebas;

/// <summary>Ficheros de solo añadir con recorte y registro de Ids incremental con compactación.</summary>
public sealed class PruebasPersistencia : IDisposable
{
    private readonly CarpetaTemporal _carpeta = new();

    public void Dispose() => _carpeta.Dispose();

    [Fact]
    public async Task Avisos_recorta_una_ultima_linea_cortada_al_abrir_y_sigue_anadiendo_bien()
    {
        var servicio = new OpcionesServicio { CarpetaDatos = _carpeta.Ruta };
        using (var primero = new RegistroAvisos(servicio, new RegistroDePrueba<RegistroAvisos>()))
        {
            await primero.RegistrarAsync(NuevoAviso(), CancellationToken.None);
        }

        await File.AppendAllTextAsync(_carpeta.Sub("avisos.jsonl"), "{\"id\":\"corta");
        var log = new RegistroDePrueba<RegistroAvisos>();
        using var segundo = new RegistroAvisos(servicio, log);
        await segundo.RegistrarAsync(NuevoAviso(), CancellationToken.None);

        Assert.Equal(2, (await segundo.LeerAsync(CancellationToken.None)).Count);
        Assert.Contains(log.Entradas, e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains("línea cortada", StringComparison.Ordinal));
    }

    [Fact]
    public async Task El_registro_de_Ids_compacta_y_recuerda_solo_los_mas_recientes()
    {
        var ids = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid()).ToList();
        var almacen = new AlmacenEstadoConsumidor(_carpeta.Ruta, "compacta", maxIdsRecordados: 3);
        await almacen.CargarAsync(CancellationToken.None);
        foreach (var id in ids)
        {
            await almacen.MarcarProcesadoAsync(id, CancellationToken.None);
        }

        var releido = new AlmacenEstadoConsumidor(_carpeta.Ruta, "compacta", maxIdsRecordados: 3);
        await releido.CargarAsync(CancellationToken.None);

        Assert.All(ids.TakeLast(3), id => Assert.True(releido.YaProcesado(id)));
        Assert.False(releido.YaProcesado(ids[0]));
        // El log incremental no crece sin límite: tras compactar se vacía.
        Assert.True(File.ReadAllLines(_carpeta.Sub("compacta.procesados.log")).Length < 3);
    }

    [Fact]
    public async Task El_registro_de_Ids_tolera_una_linea_cortada()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var almacen = new AlmacenEstadoConsumidor(_carpeta.Ruta, "cortado", maxIdsRecordados: 100);
        await almacen.CargarAsync(CancellationToken.None);
        await almacen.MarcarProcesadoAsync(a, CancellationToken.None);
        await almacen.MarcarProcesadoAsync(b, CancellationToken.None);
        await File.AppendAllTextAsync(_carpeta.Sub("cortado.procesados.log"), "1234abcd");

        var releido = new AlmacenEstadoConsumidor(_carpeta.Ruta, "cortado", maxIdsRecordados: 100);
        await releido.CargarAsync(CancellationToken.None);
        await releido.MarcarProcesadoAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.True(releido.YaProcesado(a) && releido.YaProcesado(b));
        Assert.Equal(3, File.ReadAllLines(_carpeta.Sub("cortado.procesados.log")).Length);
    }

    [Fact]
    public async Task Una_linea_corrupta_en_medio_del_registro_de_Ids_se_salta_y_se_avisa()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await File.WriteAllTextAsync(_carpeta.Sub("corrupto.procesados.log"), $"{a:N}\nbasura\n{b:N}\n");
        var log = new RegistroDePrueba<AlmacenEstadoConsumidor>();

        var almacen = new AlmacenEstadoConsumidor(_carpeta.Ruta, "corrupto", maxIdsRecordados: 100, log);
        await almacen.CargarAsync(CancellationToken.None);

        Assert.True(almacen.YaProcesado(a) && almacen.YaProcesado(b));
        Assert.Contains(log.Entradas, e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains("Línea no válida", StringComparison.Ordinal));
    }

    private static Aviso NuevoAviso() => new(
        Guid.NewGuid(), TipoAviso.RevisionHumana, Guid.NewGuid(), Guid.NewGuid(), "motivo", null, null, DateTimeOffset.UnixEpoch);
}
