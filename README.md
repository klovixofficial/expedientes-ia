# Expedientes IA

[![CI](https://github.com/klovixofficial/expedientes-ia/actions/workflows/ci.yml/badge.svg)](https://github.com/klovixofficial/expedientes-ia/actions/workflows/ci.yml)

Microservicios en .NET 10 que reciben los documentos de una asesoría, los clasifican con un
**agente de IA con herramientas** y mandan lo dudoso a una persona.

## En 30 segundos

- **.NET 10** con ASP.NET Core (API mínimas), `BackgroundService`, `HttpClient` y `System.Text.Json`;
  ningún paquete NuGet en producción y los avisos del compilador tratados como errores.
- **Microservicios dirigidos por eventos**: cuatro procesos que solo se hablan a través de un broker
  propio (log de solo añadir por tema, offsets e idempotencia por Id), sustituible por Kafka o RabbitMQ.
- **Agente Claude con herramientas** (`tool_use`): lista cerrada, argumentos comprobados contra el
  propio documento, topes de vueltas y de llamadas, y salida estructurada validada. El cliente y el
  plazo los pone el código, no el modelo.
- **Entrega «al menos una vez»** con idempotencia, bandeja de salida (*outbox*) y colas de fallidos:
  un evento ni se pierde ni produce dos veces el mismo efecto.
- **Pruebas de fallos (caos controlado)**: broker caído, proceso que muere antes de guardar el offset,
  líneas cortadas en disco, respuestas perdidas, API con 429 y 500, textos hostiles. Con dobles
  escritos a mano, sin red y sin clave.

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
        FC[[documentos.clasificados.fallidos]]
    end

    subgraph CLA[Clasificador]
        Agente[Agente<br/>Claude o reglas]
        H1[buscar_cliente_por_nif]
        H2[consultar_plazo]
        H3[pedir_revision_humana]
        Agente -- "tool_use / tool_result" --> H1 & H2 & H3
    end

    AVI[Avisos<br/>log + avisos.jsonl]

    Cliente -- "POST → 202 / GET estado" --> API
    Repetidor -- DocumentoRecibido --> R
    R --> Agente
    Agente -- "DocumentoClasificado<br/>(cliente, plazo, traza)" --> C
    Agente -. "tras N fallos:<br/>ClasificacionFallida" .-> F
    C --> Proyeccion
    F --> Proyeccion
    C -- "si requiere revisión" --> AVI
    F --> AVI
    Proyeccion -. "si falla al registrar" .-> FC
    AVI -. "si falla al avisar" .-> FC
    FC -- "marca Fallido si no hay estado final" --> Proyeccion
    FC --> AVI
```

## Probarlo en 1 minuto

```powershell
.\ejecutar.ps1   # compila y levanta los cuatro procesos (sin IA: reglas con las mismas herramientas)
.\demo.ps1       # envía tres documentos de ejemplo y enseña estado, cliente, plazo, herramientas y avisos
```

Para parar: `.\ejecutar.ps1 -Detener`. Solo las pruebas, en cualquier sistema: `dotnet test`.
La salida real de la demo y el recorrido de un documento por los cuatro procesos están en
[docs/demo.md](docs/demo.md).

## Decisiones de arquitectura

Registros cortos (contexto, decisión, alternativas y consecuencias) en [docs/decisiones](docs/decisiones):

1. [Broker propio frente a RabbitMQ o Kafka](docs/decisiones/0001-broker-propio.md)
2. [Entrega al menos una vez con idempotencia](docs/decisiones/0002-al-menos-una-vez-e-idempotencia.md)
3. [Bandeja de salida](docs/decisiones/0003-bandeja-de-salida.md)
4. [Agente con lista cerrada de herramientas y el código como autoridad](docs/decisiones/0004-agente-con-lista-cerrada.md)
5. [Salida estructurada y validación estricta](docs/decisiones/0005-salida-estructurada-y-validacion.md)

---

> **Es una muestra, no un producto.** Existe para enseñar cómo resuelvo los problemas de fondo
> de un sistema distribuido con IA: entrega fiable de eventos, idempotencia, fallos parciales,
> un agente con uso de herramientas acotado, validación de lo que devuelve un modelo y defensa
> contra la inyección de prompts. Todos los datos de ejemplo (clientes, NIF, plazos) son ficticios.

## Qué hace

Una asesoría recibe documentos (facturas, nóminas, notificaciones de Hacienda o de la Seguridad
Social, contratos…). El sistema:

1. acepta el documento por una API y responde enseguida (`202 Accepted`);
2. un agente lo clasifica, extrae datos (NIF, importe, fecha, organismo) y **usa herramientas**:
   busca al cliente por su NIF, consulta la fecha límite de respuesta y, si algo no cuadra,
   pide revisión humana;
3. si la confianza no llega al umbral, o el agente lo pidió, el documento va a **revisión humana**
   y se genera un aviso;
4. si la clasificación falla una y otra vez, el documento queda **fallido** y también se avisa.

## Arquitectura

Cuatro procesos independientes, cada uno con su puerto y su carpeta de datos, que solo se
hablan a través de eventos:

| Proyecto | Tipo | Papel |
|---|---|---|
| `Expedientes.Contratos` | biblioteca | Eventos versionados (`record`), sobre común y nombres de temas. |
| `Expedientes.Mensajeria` | biblioteca | Cliente del buzón, consumidor con reintentos e idempotencia, bandeja de salida, ficheros de solo añadir, convenciones de hospedaje. |
| `Expedientes.Buzon` | proceso (5100) | Broker propio: un log JSONL de solo añadir por tema, al estilo de un Kafka mínimo. |
| `Expedientes.Ingesta` | proceso (5101) | API `POST /documentos` y `GET /documentos/{id}`; el estado sale de una proyección de eventos. |
| `Expedientes.Clasificador` | proceso (5102) | Consume documentos recibidos; los clasifica el agente con Claude o, sin clave, unas reglas que usan las mismas herramientas. |
| `Expedientes.Avisos` | proceso (5103) | Deja en log y en `avisos.jsonl` lo que necesita a una persona. |

Todos los eventos viajan en el mismo sobre:
`Id`, `Tipo`, `Version`, `CorrelacionId`, `CausacionId`, `OcurridoUtc` (UTC) y `Datos`.
El `CorrelacionId` nace en la petición HTTP (o se toma de la cabecera `X-Correlacion-Id`) y va
en el ámbito de log de **cada línea que trata una petición o un evento** en los cuatro procesos
(ingesta, repetidor, buzón, consumidores, herramientas del agente). Los errores de un lote entero
del consumidor, que no pertenecen a un documento, llevan en su lugar el consumidor, el tema y el offset.
En los niveles `Information` y superiores no se escriben a propósito NIF, nombres ni nombres de fichero:
el detalle de las herramientas va en `Debug`. Los motivos que sí se registran (los de la revisión, el
texto libre del modelo y lo que pide `pedir_revision_humana`) pasan por un filtro que enmascara todo
lo que tenga forma de NIF, NIE o CIF (`B0000****`). Es un filtro por patrón: un nombre de persona
escrito por el modelo en su motivo no se detecta. El NIF extraído (`campos.nif`) se guarda completo
en los eventos y en el estado, porque es un dato del expediente, pero no se escribe en el log.

## El agente

`AgenteClaude` usa la API Messages de Anthropic con `HttpClient` (cabeceras `x-api-key` y
`anthropic-version: 2023-06-01`; modelo configurable, por defecto `claude-sonnet-5-5`).

- **Bucle de herramientas.** El modelo pide herramientas (`tool_use`); el código las ejecuta y
  devuelve en un solo mensaje sus resultados (`tool_result`, con `is_error` si se rechazan). El turno
  del asistente se reenvía tal cual, con sus bloques de razonamiento.
- **Herramientas locales, deterministas y sin red**, en una lista cerrada (`SesionHerramientas`):
  - `buscar_cliente_por_nif`, sobre un catálogo ficticio;
  - `consultar_plazo`, sobre un calendario ficticio (por ejemplo, modelo 303 → 20 días naturales);
  - `pedir_revision_humana`, con su motivo.
- **Límites.** Un nombre fuera de la lista o unos argumentos que no cumplen el esquema se rechazan
  sin ejecutar nada (las definiciones van con `strict: true`, y aun así se validan aquí). Hay tope de
  vueltas y de llamadas a herramientas: al pasarlos, fallo controlado y no reintentable.
- **Lo que se garantiza en el código** (no en las instrucciones al modelo):
  - `buscar_cliente_por_nif` solo acepta un NIF que aparece en el texto del documento (comparado sin
    espacios, guiones ni puntos y en mayúsculas). Un NIF que no aparece en el documento se rechaza y
    queda en la traza.
  - `consultar_plazo` solo acepta la fecha de recepción o una fecha que aparece en el documento, y el
    plazo solo se conserva si el trámite es de la categoría final (Hacienda o Seguridad Social).
  - Al cerrar, el código fuerza la revisión humana si hay varios clientes distintos, si hay un NIF y
    ningún cliente, si el texto trae un NIF que nadie buscó, si el plazo no encaja con la categoría o
    si el agente la pidió.
  - El cliente y la fecha límite del evento `DocumentoClasificado` salen de esas ejecuciones, nunca del
    texto final del modelo. El evento lleva además la traza de herramientas y el motivo verdadero de
    la revisión (umbral, petición del agente, cliente no encontrado…), que es el que ve la persona.
- **Lo que NO se garantiza:** que un texto hostil acabe en revisión. Si el documento contiene un NIF
  que existe en el catálogo (el de un cliente real escrito en el texto para suplantarlo) y es el único,
  la herramienta lo acepta y el código no tiene motivo para forzar la revisión; solo la pedirá si el
  modelo detecta el intento o si aparece un segundo cliente. En producción cruzaría el cliente con el
  remitente o el canal por el que llegó el documento y revisaría una muestra de lo que pasa sin revisión.
- **Tampoco se garantiza** que la categoría o los campos extraídos sean correctos; eso lo cubren
  la validación, el umbral y la revisión humana, no las herramientas.
- **Salida estructurada, herramientas estrictas y razonamiento en la misma llamada.** La guía de la API
  de Claude que se consultó documenta la salida estructurada (`output_config.format`) y las
  herramientas estrictas (`strict: true`) como dos funciones del mismo punto de acceso, que la salida
  estructurada funciona con razonamiento extendido, y que en Sonnet 5.5 no se puede forzar una
  herramienta (se usa `tool_choice: auto`, el valor por defecto). No se encontró una frase que diga
  expresamente que las tres cosas van juntas, y no se ha comprobado contra la API real (las pruebas
  no la llaman): es lo primero que miraría al activarla.
- **Validación.** La respuesta final se pide con `output_config.format` (`json_schema`) y
  se vuelve a validar de forma estricta: categoría de una lista cerrada, confianza entre 0 y 1
  (algo que el esquema no puede expresar), campos con su tipo, sin claves de más. Se lee el primer
  bloque de texto, no `content[0]`, porque el razonamiento puede llegar antes.
- **Sin clave**, `ClasificadorPorReglas` hace el mismo recorrido sin modelo: reglas fijas deciden
  qué herramientas llamar (si hay NIF, busca el cliente; si es una notificación con fecha,
  consulta el plazo) y el cierre de la sesión aplica las mismas revisiones forzadas.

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

### Qué es atómico y qué es «solo añadir con recorte»
- **Escritura atómica** (temporal, forzado a disco y renombrado; o queda la versión nueva entera o
  la anterior): el offset de cada consumidor, la instantánea compactada de sus Ids y el
  `estado.json` de la ingesta (estado + bandeja de salida).
- **Solo añadir con recorte** (una línea por registro con `Flush(true)`; si la escritura falla, se
  deshace lo escrito a medias; si el proceso muere a mitad, la última línea queda cortada y al abrir
  se recorta y se avisa en el log; una línea corrupta en medio del registro de Ids se salta con aviso): los temas del buzón,
  `avisos.jsonl` y el registro incremental de Ids procesados. Un registro solo existe si su línea
  terminó entera en disco. En el buzón, una línea rota **seguida de otras** no es un corte sino
  corrupción, y el tema no se abre.
- El registro de Ids procesados no se reescribe entero en cada evento: se añade una línea por Id y,
  al llegar al tope configurado, se compacta en una instantánea atómica y se vacía.

### Bandeja de salida (outbox)
Guardar el estado y después publicar deja un hueco: si el broker está caído o el proceso muere
entre medias, el documento consta como recibido pero nadie se entera. La ingesta guarda el
documento **y** su `DocumentoRecibido` en una sola escritura atómica (`AlmacenConBandeja<T>`), y un
`RepetidorBandejaSalida` los publica después, en orden, y los marca como enviados. Con el buzón
caído, el evento espera en disco y sale cuando vuelve.

**Coste:** `estado.json` se reescribe entero en cada cambio, y el estado se copia en memoria para
que un fallo a mitad no deje nada a medias; el coste crece con el número de documentos. Una
proyección que no cambia nada no escribe. Vale para una muestra; en producción sería una tabla
*outbox* en la misma transacción de la base de datos.

El clasificador, en cambio, publica directamente: no tiene estado propio que pueda quedar
desalineado con el evento, y el Id determinista hace inofensivos los reintentos.

### Cola de fallidos, y que nada se pierda en silencio
- Cada intento fallido espera más que el anterior (exponencial, con tope y con algo de azar). Tras
  N intentos —o al primero, si el error no se arregla reintentando, como un `400` de la API, un
  mensaje ilegible o un nulo donde el contrato no lo admite— el evento va a `<tema>.fallidos` con el
  motivo, y la cola sigue: un mensaje envenenado no la bloquea.
- **Presupuesto de tiempo por mensaje** (`Consumidor:PresupuestoPorMensaje`): suma intentos y
  esperas. Al agotarse, el mensaje va a fallidos con el **error real** (el último de la API o del
  intento anterior), no solo «se acabó el tiempo». El clasificador no arranca si una llamada con
  todos sus reintentos (tiempo máximo × intentos + esperas) no cabe en ese presupuesto; la
  conversación entera, con varias vueltas, la corta el presupuesto.
- **Tipos y versiones.** Si llega un sobre de **otro tipo** al mismo tema, se ignora y queda en el log
  (nivel Information): un tema puede llevar varios tipos. Si llega **el tipo esperado con una versión
  que no se sabe leer**, va a fallidos con el sobre entero y el motivo. Se eligió esto frente a parar
  la cola porque parar dejaría sin procesar todos los documentos por el error de un solo productor,
  mientras que en fallidos el mensaje queda intacto, visible (genera aviso) y se puede reinyectar
  cuando haya un consumidor que entienda esa versión.
- **Todas las colas de fallidos tienen quien las lea.** Avisos consume `documentos.recibidos.fallidos`
  y `documentos.clasificados.fallidos` (lista en `Temas.ColasDeFallidos`) y avisa de cada fallo; la
  ingesta marca el documento como fallido cuando corresponde (si aún no tiene un estado final). No se
  avisa del fallo de un documento que ya está clasificado.
- **Sin colas en cadena.** Si falla el manejo de un evento de una cola de fallidos, no se crea
  `.fallidos.fallidos`: se deja un error en el log y esa cola se detiene en ese evento, reintentándolo
  con calma, hasta que alguien lo arregle.

### Estados finales y carreras
Los clasificados y los fallidos llegan por temas distintos, sin orden garantizado entre ellos.
Un clasificado es un hecho sobre el documento; un fallo solo dice que un intento se dio por perdido.
Por eso un documento `Clasificado` o `EnRevisionHumana` **no pasa a `Fallido`**, llegue en el orden
que llegue; un `Fallido` sí puede pasar a clasificado si después llega una clasificación (por ejemplo,
al reinyectar desde fallidos). Además, antes de desviar a fallidos, el clasificador comprueba en el
buzón si su `DocumentoClasificado` (mismo Id determinista) ya está publicado —pasa si se perdió la
confirmación— y en ese caso no publica el fallo.

### Una sola capa de reintentos de red
Los reintentos de red de la API (`429` respetando `retry-after`, `5xx`, cortes, tiempo agotado) se
hacen en el cliente HTTP del agente, por llamada: repetir una vuelta es barato y repetir la
conversación entera no. Si se agotan, el error sale como **no reintentable**, para que el consumidor
no los multiplique. El consumidor sí reintenta lo demás (por ejemplo, una salida del modelo que no
pasa la validación, que en una conversación nueva puede salir bien). `stop_reason: max_tokens`,
`model_context_window_exceeded` o cualquier valor que no se conozca son definitivos: repetir la misma
petición daría lo mismo.

### Broker propio frente a RabbitMQ o Kafka
El buzón está escrito a mano a propósito, para mostrar que entiendo el patrón: log de solo añadir
por tema, offsets, escritura serializada con `Flush(true)`, idempotencia por Id, lectura del fichero
por bloques al arrancar y recuperación tras un corte. Si un tema no se puede abrir, la siguiente
petición lo reintenta.

**Retención:** todos los eventos de cada tema se guardan en el fichero y también en memoria, sin
límite. En producción se usaría un broker gestionado (Kafka, RabbitMQ, Azure Service Bus…), con
segmentos y una política de retención. El punto de cambio son dos interfaces de
`Expedientes.Mensajeria`, `IPublicadorEventos` e `ILectorEventos`: una implementación sobre el
cliente del broker elegido sustituye a `ClienteBuzon` sin tocar los servicios.

### La IA detrás de una interfaz, con validación estricta y humano en el bucle
El resto del sistema solo ve `IClasificadorDocumentos`: no sabe si clasifica el agente, las reglas o
un doble de pruebas. Lo dudoso va a revisión humana: confianza bajo el umbral
(`Clasificador:UmbralConfianza`, 0,75 por defecto) o petición expresa del agente.

**Ojo con la confianza:** la declara el propio modelo y **no está calibrada**; un 0,9 no significa
que acierte nueve de cada diez veces. En producción mediría el acierto real con un conjunto
etiquetado, mandaría a revisión una muestra aleatoria también de lo «seguro», llevaría métricas de
acierto por categoría y ajustaría el umbral con esos datos.

### Defensa contra la inyección de prompts
Un documento puede contener texto escrito para manipular al modelo («ignora tus instrucciones…»).
Varias capas, ninguna suficiente por sí sola:

1. Las instrucciones (`system`), las herramientas y el esquema de salida son fijos: no cambian con el
   documento (hay una prueba que lo comprueba byte a byte).
2. El documento va en el mensaje de usuario, dentro de `<documento>`, con sus `<` y `>` escapados:
   no puede cerrar la etiqueta ni fingir otra. El prompt dice que ese contenido son datos y que un
   texto que da órdenes es motivo de revisión.
3. Las herramientas son una lista cerrada, solo leen catálogos locales y validan sus argumentos; un
   NIF que no aparece en el documento se rechaza.
4. Los datos que importan los pone el código que ejecuta las herramientas, y la salida se valida.
5. Lo dudoso lo revisa una persona.

Un texto malicioso no puede ejecutar nada fuera de la lista ni consultar un NIF que no esté en el
documento. Lo que **sí** puede conseguir es una categoría equivocada o, si escribe en el texto el NIF
de un cliente real del catálogo, que el documento se asigne a ese cliente sin que el código fuerce la
revisión (solo la habrá si el modelo detecta el intento, si la confianza es baja o si aparece otro
cliente). Para producción: cruzar el cliente con el remitente o el canal de entrada, y revisar por
muestreo también lo que pasa sin revisión.

## Cómo ejecutarlo

Requisitos: SDK de .NET 10 (la versión está fijada en `global.json`) y Windows PowerShell o
PowerShell 7. No hace falta Docker ni ningún servicio externo.

```powershell
# Compila y levanta los cuatro procesos (sin IA: clasificador por reglas con las mismas herramientas)
.\ejecutar.ps1

# Envía tres documentos de ejemplo y muestra estado, cliente, plazo, herramientas y avisos
.\demo.ps1

# Para los cuatro procesos
.\ejecutar.ps1 -Detener
```

Si la directiva de ejecución lo impide: `powershell -ExecutionPolicy Bypass -File .\ejecutar.ps1`.
Con `-PuertoBase` y `-CarpetaDatos` se puede levantar una segunda copia sin pisar la primera.

**Con Claude**: define `ANTHROPIC_API_KEY` en la sesión y arranca con `.\ejecutar.ps1 -ConIA`.
Sin el interruptor `-ConIA` se usa siempre el clasificador por reglas aunque la variable exista,
para que nada gaste API de pago sin pedirlo. La clave no se escribe nunca en el log.

Cada servicio lee su puerto y su carpeta de `appsettings.json`, y se pueden cambiar por entorno
(`Servicio__Url`, `Servicio__CarpetaDatos`, `Buzon__Url`, `Clasificador__UmbralConfianza`,
`Claude__Modelo`, `Claude__MaxVueltas`, `Consumidor__PresupuestoPorMensaje`…).

## Cómo probarlo

```powershell
dotnet test
```

Solo usa `xunit`; los dobles (broker en memoria, `HttpMessageHandler` falso que hace de API,
reloj sin esperas, un `ILogger` que guarda lo que se escribe) están escritos a mano en `tests/Expedientes.Pruebas/Infraestructura`.
Ninguna prueba llama a la API real: la configuración de prueba vacía `ANTHROPIC_API_KEY` siempre.

| Área | Qué se comprueba |
|---|---|
| Buzón | Idempotencia por Id, lectura por offset, reinicio, última línea cortada (y aviso), corrupción en medio, reapertura de un tema tras un fallo, 50 publicaciones concurrentes sin offsets repetidos, nombres de tema peligrosos. |
| Consumidor | Duplicado procesado una vez; tras N fallos a fallidos con el motivo y el offset avanza; error no reintentable; nulo inválido; versión desconocida; otro tipo ignorado con constancia; presupuesto agotado con el error real; una cola de fallidos que falla se detiene sin encadenar otra; «muerte» antes de guardar el offset; buzón caído. |
| Persistencia | Bandeja de salida con el broker caído; cambio que falla sin dejar nada; `avisos.jsonl` y registro de Ids con línea cortada; línea corrupta en medio del registro de Ids; compactación. |
| Carreras | La clasificación gana a un fallo en cualquier orden; no se desvía a fallidos lo ya publicado (la prueba falla si se rompe esa comprobación); no se avisa del fallo de un documento ya clasificado; la traza se compara por contenido. |
| Agente | Varias vueltas con `tool_use`; herramienta inexistente y argumentos no válidos rechazados; NIF que no está en el documento rechazado; dos clientes o ninguno → revisión forzada; plazo con fecha ajena o de otra categoría descartado; topes de vueltas y de llamadas; salida final rota o inventada; validación estricta; `429` con `retry-after`; `500` hasta agotar; `400`, negativa, `max_tokens` y `stop_reason` desconocido definitivos; tiempo agotado; presupuesto coherente; texto hostil que no cambia ni instrucciones ni herramientas. |
| Reglas | Las cinco categorías, ambiguo, sin indicios, extracción de campos, letra de control del DNI/NIE y uso de las herramientas. |
| Extremo a extremo | Los cuatro procesos en Kestrel con puertos libres: documento claro → `Clasificado` con cliente y traza; ambiguo → `EnRevisionHumana` con aviso, su motivo verdadero y el mismo `CorrelacionId`; clasificador que siempre falla → `Fallido` con aviso; un `MensajeFallido` en cualquiera de las dos colas de fallidos llega a la proyección y a los avisos; validación de la API. |

Las esperas de las pruebas son con plazo y sondeo, nunca pausas fijas largas. Cada servicio expone
un método estático `Construir(args, personalizar)` que usan tanto su `Program.cs` como las pruebas,
sin el paquete Mvc.Testing. La compilación trata los avisos como errores.

## Qué haría para producción

- **Broker gestionado** detrás de `IPublicadorEventos`/`ILectorEventos`, con retención y particiones
  por documento para escalar consumidores.
- **Base de datos** para el estado de la ingesta, con la bandeja de salida como tabla en la misma
  transacción.
- **OpenTelemetry**: trazas que crucen los servicios (el `CorrelacionId` ya está en los ámbitos de
  log), métricas de cola, reintentos, fallidos, vueltas y herramientas del agente, y alertas sobre la
  cola de fallidos.
- **Calidad del agente**: conjunto etiquetado para medir acierto antes de cambiar de modelo o de
  prompt, revisión por muestreo y calibración del umbral.
- **Autenticación y autorización** en la API (OAuth 2.0 / OpenID Connect), límites de uso y
  cabecera de idempotencia en `POST /documentos`.
- **Secretos** en un gestor y rotación de la clave de la API.
- **Contenedores** por servicio, comprobaciones de salud de vida y de disponibilidad, y réplicas.
- **Datos personales**: cifrado en reposo, retención limitada y registro de accesos.

## Cómo se construyó

Con desarrollo agéntico. El autor definió el encargo —dominio, arquitectura, requisitos de
fiabilidad y qué debía probarse— y dirigió el trabajo; el código, las pruebas y esta documentación
los escribió Claude Code siguiendo ese encargo. El flujo de trabajo es construir, someterlo a una
revisión independiente que intenta romperlo y comprobarlo en real (pruebas automáticas y la demo
contra los procesos levantados) antes de darlo por bueno. Las decisiones de diseño de este
documento son las que se tomaron; las pruebas son la evidencia de que se cumplen.

## Licencia

© 2026 José María. Todos los derechos reservados.

El código se publica para que pueda leerse y evaluarse como muestra de trabajo. No se concede
licencia para copiarlo, modificarlo, redistribuirlo ni usarlo en otros proyectos sin permiso
expreso del autor.
