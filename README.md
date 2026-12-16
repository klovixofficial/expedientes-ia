# Expedientes IA

Muestra de arquitectura en **.NET 10**: microservicios dirigidos por eventos que clasifican
documentos de una asesoría con IA, con humano en el bucle para lo dudoso.

> **Es una muestra, no un producto.** Existe para enseñar cómo resuelvo los problemas de fondo
> de un sistema distribuido con IA: entrega fiable de eventos, idempotencia, fallos parciales,
> validación de lo que devuelve un modelo y defensa contra la inyección de prompts.
> Todos los datos de ejemplo son ficticios.

## Qué hace

Una asesoría recibe documentos (facturas, nóminas, notificaciones de Hacienda o de la Seguridad
Social, contratos…). El sistema:

1. acepta el documento por una API y responde enseguida (`202 Accepted`);
2. lo clasifica con IA y extrae datos (NIF, importe, fecha, organismo);
3. si la confianza no llega al umbral, lo manda a **revisión humana** y genera un aviso;
4. si la clasificación falla una y otra vez, lo marca como **fallido** y también avisa.

## Arquitectura

Cuatro procesos independientes, cada uno con su puerto y su carpeta de datos, que solo se
hablan a través de eventos:

| Proyecto | Tipo | Papel |
|---|---|---|
| `Expedientes.Contratos` | biblioteca | Eventos versionados (`record`), sobre común y nombres de temas. |
| `Expedientes.Mensajeria` | biblioteca | Cliente del buzón, consumidor con reintentos e idempotencia, bandeja de salida, convenciones de hospedaje. |
| `Expedientes.Buzon` | proceso (5100) | Broker propio: un log JSONL de solo-añadir por tema, al estilo de un Kafka mínimo. |
| `Expedientes.Ingesta` | proceso (5101) | API `POST /documentos` y `GET /documentos/{id}`; el estado sale de una proyección de eventos. |
| `Expedientes.Clasificador` | proceso (5102) | Consume documentos recibidos y los clasifica con Claude o con reglas. |
| `Expedientes.Avisos` | proceso (5103) | Deja en log y en `avisos.jsonl` lo que necesita a una persona. |

```mermaid
flowchart LR
    Cliente([Cliente])

    subgraph ING[Ingesta]
        API[API /documentos]
        Estado[(Estado + bandeja de salida<br/>una escritura atómica)]
        Repetidor[Repetidor de la bandeja]
        Proyeccion[Proyección de estados]
        API --> Estado --> Repetidor
        Proyeccion --> Estado
    end

    subgraph BUZ[Buzón]
        R[[documentos.recibidos]]
        C[[documentos.clasificados]]
        F[[documentos.recibidos.fallidos]]
    end

    CLA[Clasificador<br/>Claude o reglas]
    AVI[Avisos<br/>log + avisos.jsonl]

    Cliente -- "POST → 202 / GET estado" --> API
    Repetidor -- DocumentoRecibido --> R
    R --> CLA
    CLA -- DocumentoClasificado --> C
    CLA -. "tras N fallos:<br/>ClasificacionFallida" .-> F
    C --> Proyeccion
    F --> Proyeccion
    C -- "si requiere revisión" --> AVI
    F --> AVI
```

Todos los eventos viajan en el mismo sobre:
`Id`, `Tipo`, `Version`, `CorrelacionId`, `CausacionId`, `OcurridoUtc` (UTC) y `Datos`.
El `CorrelacionId` nace en la petición HTTP (o se toma de la cabecera `X-Correlacion-Id`) y
aparece en cada línea de log de los cuatro procesos, así que un documento se puede seguir de
punta a punta.

## Decisiones de diseño y por qué

### Entrega «al menos una vez» + idempotencia
Ningún broker real garantiza «exactamente una vez» de punta a punta, así que el sistema asume que
un evento puede llegar repetido y se protege en el consumidor:

- `ConsumidorEventos<T>` guarda los Ids procesados de forma persistente y descarta los repetidos.
- El offset se guarda **solo después** de procesar el evento o de desviarlo a fallidos. Si el
  proceso muere antes, el evento se vuelve a leer: nunca se pierde.
- El orden es procesar → anotar el Id → guardar el offset. Si muere entre los dos últimos pasos,
  el evento se relee pero su Id ya consta y no se repite el efecto (hay una prueba que lo simula).
- Los eventos derivados llevan **Ids deterministas** (`IdDeterminista`, derivado del evento que
  los causa). Si el clasificador reintenta, publica el mismo Id y el buzón lo descarta.
- Todo lo persistente se escribe en un temporal, se fuerza a disco y se renombra: o queda la versión
  nueva entera o la anterior, nunca un fichero a medias.

### Bandeja de salida (outbox)
Guardar el estado y después publicar deja un hueco: si el broker está caído o el proceso muere
entre medias, el documento consta como recibido pero nadie se entera. La ingesta guarda el
documento **y** su `DocumentoRecibido` en una sola escritura atómica (`AlmacenConBandeja<T>`), y un
`RepetidorBandejaSalida` los publica después, en orden, y los marca como enviados. Con el buzón
caído, el evento espera en disco y sale cuando vuelve. En producción esto sería una tabla
*outbox* en la misma transacción de la base de datos.

El clasificador, en cambio, publica directamente: no tiene estado propio que pueda quedar
desalineado con el evento, y el Id determinista hace inofensivos los reintentos.

### Cola de fallidos
Cada intento fallido espera más que el anterior (exponencial, con tope y con algo de azar para que
varios consumidores no reintenten a la vez). Tras N intentos —o al primero, si el error no se
arregla reintentando, como un `400` de la API o un mensaje ilegible— el evento va a
`<tema>.fallidos` con el motivo, y el consumidor sigue con el siguiente: un mensaje envenenado no
bloquea la cola. La ingesta y los avisos consumen esa cola, así que un fallo nunca es silencioso.

### Broker propio frente a RabbitMQ o Kafka
El buzón está escrito a mano a propósito, para mostrar que entiendo el patrón: log de
solo-añadir por tema, offsets, escritura serializada con `Flush(true)`, idempotencia por Id y
recuperación tras un corte (una última línea cortada se descarta y se avisa; una línea corrupta en
medio impide arrancar, porque servir un log con huecos sería peor).

**En producción se usaría un broker gestionado** (Kafka, RabbitMQ, Azure Service Bus…). El punto
de cambio son dos interfaces de `Expedientes.Mensajeria`: `IPublicadorEventos` e
`ILectorEventos`. Una implementación sobre el cliente del broker elegido sustituye a
`ClienteBuzon` sin tocar los servicios; el consumidor, la idempotencia y la cola de fallidos siguen
valiendo (con Kafka, el offset pasaría a confirmarse en el propio broker).

### La IA detrás de una interfaz, con validación estricta y humano en el bucle
`IClasificadorDocumentos` tiene dos implementaciones:

- `ClasificadorClaude`: API Messages de Anthropic con `HttpClient` (cabeceras `x-api-key` y
  `anthropic-version: 2023-06-01`), modelo configurable (por defecto `claude-sonnet-5-5`),
  tiempo máximo por llamada y reintentos ante `429`/`5xx` respetando `retry-after`. Un `400` es
  definitivo. Solo se activa si existe `ANTHROPIC_API_KEY`.
- `ClasificadorPorReglas`: determinista y sin red. Es el que se usa sin clave y en las pruebas.

La salida del modelo se trata como entrada no fiable: tiene que ser JSON exacto, con una categoría
de una lista cerrada, confianza entre 0 y 1 y campos con su tipo. Cualquier otra cosa es un fallo
(reintentable), nunca un resultado «arreglado». Por debajo del umbral configurable
(`Clasificador:UmbralConfianza`, 0,75 por defecto), el documento queda `EnRevisionHumana`.

### Defensa contra la inyección de prompts
Un documento puede contener texto escrito para manipular al modelo («ignora tus instrucciones…»).
Tres capas, ninguna suficiente por sí sola:

1. Las instrucciones van en `system` y no contienen nada del documento. El documento va en el
   mensaje de usuario, dentro de `<documento>`, con sus `<` y `>` escapados: no puede cerrar la
   etiqueta ni fingir otra. El prompt dice expresamente que ese contenido son datos.
2. La validación estricta limita lo que el modelo puede devolver.
3. Lo dudoso lo revisa una persona.

Lo peor que consigue un texto malicioso es una categoría equivocada que pasa por revisión.

## Cómo ejecutarlo

Requisitos: SDK de .NET 10 (la versión está fijada en `global.json`) y Windows PowerShell o
PowerShell 7. No hace falta Docker ni ningún servicio externo.

```powershell
# Compila y levanta el buzón y los tres servicios (sin IA: clasificador por reglas)
.\ejecutar.ps1

# Envía tres documentos de ejemplo y muestra su estado y los avisos
.\demo.ps1

# Para todos los procesos
.\ejecutar.ps1 -Detener
```

Si la directiva de ejecución lo impide: `powershell -ExecutionPolicy Bypass -File .\ejecutar.ps1`.
Los datos quedan en `.\datos\<servicio>` y los logs en `.\datos\logs`.

**Con Claude**: define `ANTHROPIC_API_KEY` en la sesión y arranca con `.\ejecutar.ps1 -ConIA`.
Sin el interruptor `-ConIA` se usa siempre el clasificador por reglas aunque la variable exista,
para que nada gaste API de pago sin pedirlo. La clave no se escribe nunca en el log.

Cada servicio lee su puerto y su carpeta de `appsettings.json` y se pueden cambiar por entorno
(`Servicio__Url`, `Servicio__CarpetaDatos`, `Buzon__Url`, `Clasificador__UmbralConfianza`,
`Claude__Modelo`…).

## Cómo probarlo

```powershell
dotnet test
```

Solo usa `xunit`; los dobles (broker en memoria, `HttpMessageHandler` falso, reloj sin esperas,
logger que captura) están escritos a mano en `tests/Expedientes.Pruebas/Infraestructura`. Ninguna
prueba llama a la API real: la configuración de prueba vacía `ANTHROPIC_API_KEY` siempre.

| Área | Qué se comprueba |
|---|---|
| Buzón | Idempotencia por Id, lectura por offset, reinicio, última línea cortada (y aviso en el log), corrupción en medio, 50 publicaciones concurrentes sin offsets repetidos, nombres de tema peligrosos. |
| Consumidor | Duplicado procesado una vez; tras N fallos va a fallidos con el motivo y el offset avanza; error no reintentable; «muerte» antes de guardar el offset sin reprocesar; buzón caído. |
| Bandeja de salida | Con el broker caído el evento persiste en disco y se envía al volver; un cambio que falla no deja nada a medias. |
| `ClasificadorClaude` | Respuesta buena (cabeceras y modelo), bloques de razonamiento previos, JSON roto, categoría inventada, salidas inválidas, `429` con `retry-after`, `500` hasta agotar, `400` definitivo, negativa del modelo, tiempo agotado, texto con «ignora tus instrucciones» que viaja como dato. |
| Reglas | Casos típicos de las cinco categorías, ambiguo, sin indicios, extracción de campos y letra de control del DNI/NIE. |
| Extremo a extremo | Los cuatro procesos en Kestrel con puertos libres: un documento claro acaba `Clasificado`; uno ambiguo, `EnRevisionHumana` con aviso y el mismo `CorrelacionId`; con un clasificador que siempre falla, `Fallido` con aviso. Validación de la API. |

Las esperas de las pruebas son con plazo y sondeo, nunca pausas fijas largas. Cada servicio expone
un método estático `Construir(args, personalizar)` que usan tanto su `Program.cs` como las pruebas,
sin el paquete Mvc.Testing. La compilación trata los avisos como errores.

## Qué haría para producción

- **Broker gestionado** (Kafka, RabbitMQ o el de la nube que se use) detrás de
  `IPublicadorEventos`/`ILectorEventos`, y particiones por documento para escalar consumidores.
- **Base de datos** para el estado de la ingesta, con la bandeja de salida como tabla en la misma
  transacción (el fichero único que se reescribe entero aquí no aguanta volumen).
- **OpenTelemetry**: trazas que crucen los servicios (el `CorrelacionId` ya está en los ámbitos de
  log), métricas de cola, reintentos y fallidos, y alertas sobre la cola de fallidos.
- **Autenticación y autorización** en la API (OAuth 2.0 / OpenID Connect), límites de uso y
  cabecera de idempotencia en `POST /documentos`.
- **Secretos** en un gestor (no en variables de entorno sueltas) y rotación de la clave de la API.
- **Contenedores** por servicio, comprobaciones de salud de vida y de disponibilidad, y despliegue
  con réplicas.
- **Datos personales**: cifrado en reposo, retención limitada y registro de accesos, porque los
  documentos de una asesoría los contienen.
- **Evaluación del clasificador** con un conjunto etiquetado antes de cambiar de modelo o de prompt.

## Cómo se construyó

Con desarrollo agéntico. El autor definió el encargo —dominio, arquitectura, requisitos de
fiabilidad y qué debía probarse— y dirigió el trabajo; el código, las pruebas y esta documentación
los escribió Claude Code siguiendo ese encargo. El flujo de trabajo es construir, someterlo a una
revisión independiente que intenta romperlo y comprobarlo en real (pruebas automáticas y la demo
contra los procesos levantados) antes de darlo por bueno. Las decisiones de diseño de este
documento son las que se tomaron; las pruebas son la evidencia de que se cumplen.
