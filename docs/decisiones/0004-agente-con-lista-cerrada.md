# 4. Agente con lista cerrada de herramientas y el código como autoridad

**Estado:** aceptada.

## Contexto

El clasificador es un agente: el modelo decide qué consultar (cliente, plazo, revisión) en un bucle
de `tool_use` y `tool_result`. Pero el texto del documento lo escribe un tercero y puede intentar
manipular al modelo, y el modelo puede equivocarse o inventar datos.

## Decisión

- **Lista cerrada** de tres herramientas locales, deterministas y sin red: `buscar_cliente_por_nif`,
  `consultar_plazo` y `pedir_revision_humana`. Cualquier otro nombre se rechaza sin ejecutar nada.
- **Argumentos comprobados contra el documento**: un NIF que no aparece en el documento se rechaza, y
  la fecha tiene que ser del documento o la de recepción. Lo rechazado vuelve al modelo como error y
  queda en la traza.
- **Topes** de vueltas y de llamadas; al pasarlos, fallo controlado y sin reintento.
- **El código decide**: el cliente y la fecha límite del resultado salen de lo que ejecutaron las
  herramientas, no del texto final del modelo. Al cerrar, el código fuerza la revisión humana si hay
  varios clientes, ninguno, un NIF en el texto que nadie buscó, un plazo que no encaja con la
  categoría o una petición del agente.
- Sin clave de API, unas reglas fijas recorren las **mismas** herramientas, con las mismas garantías.

## Alternativas

- **Dejar que el modelo escriba el cliente y el plazo en su respuesta**: más corto, pero cualquier
  texto hostil podría colar un cliente que no es.
- **Herramientas abiertas** (consultas libres, red): más potentes y mucho más difíciles de acotar.

## Consecuencias

- Un texto malicioso no puede ejecutar nada fuera de la lista ni consultar un NIF que no esté en el
  documento. **No está garantizado** que acabe en revisión: si escribe el NIF de un cliente real del
  catálogo y es el único, el documento se asigna a ese cliente y el código no tiene motivo para
  forzar la revisión (solo la habrá si el modelo detecta el intento, si la confianza es baja o si
  aparece otro cliente). En producción se cruzaría el cliente con el remitente o el canal de entrada
  y se revisaría por muestreo también lo que pasa sin revisión.
- Las garantías se prueban sin modelo, con un servidor HTTP falso que simula la API.
- Que la categoría y los campos sean correctos no lo garantizan las herramientas: lo cubren la
  validación, el umbral y la revisión humana.
