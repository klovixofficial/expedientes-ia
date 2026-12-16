using System.Text;
using Expedientes.Clasificador;

// Los logs pueden ir a un fichero (ejecutar.ps1 redirige la salida): siempre en UTF-8.
Console.OutputEncoding = Encoding.UTF8;
await ServicioClasificador.Construir(args).RunAsync();
