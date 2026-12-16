# 2. Entrega al menos una vez con idempotencia

**Estado:** aceptada.

## Contexto

Entre procesos, cualquier paso puede fallar a medias: el broker confirma y la respuesta se pierde,
el consumidor procesa y muere antes de guardar por dónde va. Ningún broker real garantiza «exactamente
una vez» de punta a punta.

## Decisión

Entrega **al menos una vez**, y que repetir no tenga efecto:

- El consumidor guarda el offset **solo después** de procesar el evento o de desviarlo a fallidos.
- Antes de procesar, descarta los Ids ya procesados, que guarda en disco. El orden es procesar →
  anotar el Id → guardar el offset; si muere entre los dos últimos pasos, el evento se relee pero no
  se repite el efecto.
- Los eventos derivados llevan **Ids deterministas** (derivados del evento que los causa): si un
  servicio reintenta, publica el mismo Id y el broker lo descarta.
- Tras N intentos, o al primero si el error no se arregla reintentando, el evento va a
  `<tema>.fallidos` con el motivo real y la cola sigue. Un presupuesto de tiempo por mensaje evita que
  un solo documento la tenga parada.

## Alternativas

- **Como mucho una vez** (guardar el offset antes de procesar): más simple, pero pierde eventos.
- **Transacciones distribuidas**: no existen entre un fichero, un broker y una API externa, y en
  general cuestan más de lo que resuelven.

## Consecuencias

- Los manejadores deben tolerar ser llamados de nuevo si fallaron a mitad.
- Los Ids procesados se recuerdan hasta un tope; los más antiguos ya los cubre el offset.
- Una cola de fallidos no tiene otra detrás: si falla su manejo, se detiene con un error en el log.
