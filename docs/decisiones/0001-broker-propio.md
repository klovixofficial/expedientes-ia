# 1. Broker propio frente a RabbitMQ o Kafka

**Estado:** aceptada.

## Contexto

Los servicios se comunican por eventos. La muestra debe poder ejecutarse en cualquier equipo con
el SDK de .NET, sin Docker ni servicios externos, y debe dejar ver que se entiende cómo funciona un
broker por dentro: offsets, durabilidad, idempotencia y recuperación tras un corte.

## Decisión

Un broker pequeño escrito a mano (`Expedientes.Buzon`): un log de solo añadir por tema en un fichero
JSONL, con escritura serializada por tema y `Flush(true)` antes de confirmar, idempotencia por el Id
del evento, lectura por offset y reconstrucción del índice al arrancar (una última línea cortada se
descarta y se avisa; una línea rota en medio impide abrir el tema).

Los servicios no lo conocen directamente: solo ven `IPublicadorEventos` e `ILectorEventos`.

## Alternativas

- **RabbitMQ o Kafka en contenedores.** Es lo que se usaría en producción, pero obliga a instalar
  Docker para probar la muestra y esconde justo lo que se quiere enseñar.
- **Un canal en memoria.** Sencillo, pero no sobrevive a un reinicio: no permitiría probar la
  durabilidad ni la recuperación.

## Consecuencias

- La muestra arranca con `dotnet` y nada más, y las pruebas levantan el broker real en proceso.
- No hay retención: cada tema guarda todos sus eventos en disco y en memoria. Tampoco hay
  particiones, réplicas ni grupos de consumidores.
- Para producción se sustituye por un broker gestionado implementando las dos interfaces; el
  consumidor, la idempotencia y las colas de fallidos siguen valiendo.
