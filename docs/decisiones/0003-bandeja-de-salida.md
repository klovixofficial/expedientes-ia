# 3. Bandeja de salida

**Estado:** aceptada.

## Contexto

La ingesta guarda el documento y publica `DocumentoRecibido`. Si guarda y después publica, y el
broker está caído o el proceso muere entre medias, el documento consta como recibido pero nadie se
entera: se queda en «Recibido» para siempre.

## Decisión

El estado del servicio y los eventos que provoca se escriben **juntos en una sola escritura atómica**
(`AlmacenConBandeja<T>`: fichero temporal, forzado a disco y renombrado). Un repetidor en segundo
plano publica los pendientes en orden y los marca como enviados; si el broker no responde, espera y
reintenta, con los eventos a salvo en disco.

## Alternativas

- **Publicar primero y guardar después**: el fallo contrario, un evento de un documento que no existe.
- **Publicar dentro de un `try` y reintentar en memoria**: se pierde todo si el proceso muere.

## Consecuencias

- Ningún evento se pierde aunque el broker esté caído; puede publicarse dos veces (si el proceso
  muere entre publicar y marcar), y lo absorbe la idempotencia del broker.
- El fichero completo se reescribe en cada cambio y el estado se copia en memoria para que un fallo
  no deje nada a medias: el coste crece con el número de documentos. En producción sería una tabla
  *outbox* en la misma transacción de la base de datos.
- El clasificador no la necesita: no tiene estado propio y sus Ids deterministas hacen inofensivos
  los reintentos.
