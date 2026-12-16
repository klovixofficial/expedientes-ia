# 5. Salida estructurada y validación estricta

**Estado:** aceptada.

## Contexto

La respuesta final del modelo se convierte en un evento que leen otros servicios. Un JSON mal
formado, una categoría inventada o una confianza de 1,7 no pueden llegar a ese evento.

## Decisión

Dos barreras:

1. **Salida estructurada** en la API: la respuesta final se pide con `output_config.format` y un
   esquema JSON (categoría como enumeración cerrada, campos con su tipo, sin claves de más). Las
   herramientas se declaran con `strict: true`.
2. **Validación estricta en el código**, aunque la API ya imponga el esquema: JSON exacto, categoría
   de la lista, confianza entre 0 y 1 (algo que el esquema no puede expresar), fechas `AAAA-MM-DD`,
   textos con longitud máxima. Lo que no encaje es un fallo; nunca se «arregla» ni se adivina.

Además, se lee el primer bloque de texto y no `content[0]`, porque el razonamiento puede llegar antes.

## Alternativas

- **Solo pedir JSON en el prompt**: funciona casi siempre, y el «casi» acaba en producción.
- **Solo confiar en el esquema de la API**: no cubre rangos ni longitudes, y ata la corrección a un
  proveedor concreto.

## Consecuencias

- Una salida inválida es un error reintentable: una conversación nueva puede salir bien. Si se agotan
  los intentos, el documento va a fallidos y se avisa.
- La confianza la declara el modelo y no está calibrada; el umbral de revisión debe ajustarse con
  datos etiquetados.
- La guía de la API consultada documenta la salida estructurada y las herramientas estrictas como
  funciones del mismo punto de acceso, y la salida estructurada como compatible con el razonamiento
  extendido. No se ha comprobado contra la API real que las tres vayan juntas en la misma llamada.
