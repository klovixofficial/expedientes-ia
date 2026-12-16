namespace Expedientes.Mensajeria;

/// <summary>Cálculo de la espera entre reintentos: exponencial, con tope y con algo de azar.</summary>
public static class EsperaReintento
{
    /// <summary>
    /// Espera para el <paramref name="intento"/> (1 = primer reintento). Se dobla en cada intento
    /// hasta <paramref name="maxima"/> y se toma un punto entre la mitad y el total
    /// («equal jitter») para que varios consumidores no reintenten a la vez.
    /// </summary>
    /// <param name="azar">Valor en [0, 1). Se inyecta para que las pruebas sean deterministas.</param>
    public static TimeSpan Calcular(int intento, TimeSpan esperaBase, TimeSpan maxima, double azar)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(intento, 1);
        if (azar is < 0 or >= 1 || double.IsNaN(azar))
        {
            throw new ArgumentOutOfRangeException(nameof(azar), azar, "El azar debe estar en [0, 1).");
        }

        var exponente = Math.Min(intento - 1, 30);
        var tope = Math.Min(esperaBase.TotalMilliseconds * Math.Pow(2, exponente), maxima.TotalMilliseconds);
        return TimeSpan.FromMilliseconds((tope / 2) + (azar * tope / 2));
    }
}
