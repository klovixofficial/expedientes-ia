# Demo: salida real

Ejecución real del 16/12/2026, en Windows, sin clave de API (clasificador por reglas con las mismas
herramientas que el agente). Todos los datos son ficticios. Para no chocar con otra copia en marcha se
levantó en los puertos 5300 a 5303:

```powershell
.\ejecutar.ps1 -PuertoBase 5300 -CarpetaDatos .\datos-5300 -Configuracion Debug
.\demo.ps1 -UrlIngesta http://127.0.0.1:5301 -UrlAvisos http://127.0.0.1:5303
```

## Salida de `demo.ps1`

```text
POST /documentos -> 202  Location: /documentos/01a27eca-fa7e-7dfe-87ea-2da66b5fe2ca
POST /documentos -> 202  Location: /documentos/01a27eca-faf7-7b08-9329-73384b553d52
POST /documentos -> 202  Location: /documentos/01a27eca-fb12-7c2d-8afc-fa4b6f577cf7

Esperando a que se clasifiquen...

Fichero                      Estado           Categoria                   Confianza Importe Cliente Limite     Herramientas
-------                      ------           ---------                   --------- ------- ------- ------     ------------
factura-ejemplo.txt          Clasificado      Factura                          0,95 1210,00 C-001              buscar_cliente_por_nif
reclamacion-tgss-ejemplo.txt Clasificado      NotificacionSeguridadSocial      0,95  845,30         2027-01-01 consultar_plazo
escrito-ambiguo.txt          EnRevisionHumana NotificacionSeguridadSocial      0,41

Avisos generados para estos documentos: 1

Tipo           Documento                            Motivo
----           ---------                            ------
RevisionHumana 01a27eca-fb12-7c2d-8afc-fa4b6f577cf7 Confianza 0,41 por debajo del umbral 0,75.
```

- La factura lleva un NIF que está en el catálogo ficticio: la herramienta encuentra al cliente `C-001`.
- La reclamación de la Seguridad Social tiene fecha de notificación 02/12/2026: la herramienta de
  plazos da 30 días naturales (calendario ficticio) y la fecha límite 01/01/2027.
- El escrito ambiguo tiene un indicio de dos categorías distintas: confianza baja, revisión humana y
  un aviso con el motivo verdadero.

## Un documento por los cuatro procesos

Las líneas de log de la factura, filtradas por su `CorrelacionId` (`01a27eca-fa6b-7540-917d-b4af58574d29`)
y ordenadas por hora. Lo único recortado (`[…]`) es el ámbito de petición que añade ASP.NET Core
(identificadores de traza y de conexión); lo demás es la línea tal cual.

```text
[ingesta]      12:19:21.396 info: Expedientes.Ingesta.ServicioIngesta[0] => […] => CorrelacionId=01a27eca-fa6b-7540-917d-b4af58574d29 Documento 01a27eca-fa7e-7dfe-87ea-2da66b5fe2ca (207 caracteres) recibido
[buzon]        12:19:21.417 info: Expedientes.Buzon.RegistroTemas[0] => […] => CorrelacionId=01a27eca-fa6b-7540-917d-b4af58574d29 EventoId=01a27eca-fa7f-7817-aca8-3db249198818 Tema=documentos.recibidos Tema documentos.recibidos abierto con 0 eventos
[buzon]        12:19:21.428 info: Expedientes.Buzon.RegistroTemas[0] => […] => CorrelacionId=01a27eca-fa6b-7540-917d-b4af58574d29 EventoId=01a27eca-fa7f-7817-aca8-3db249198818 Tema=documentos.recibidos Tema documentos.recibidos: evento 01a27eca-fa7f-7817-aca8-3db249198818 (DocumentoRecibido) añadido en el offset 0
[ingesta]      12:19:21.438 info: Expedientes.Mensajeria.RepetidorBandejaSalida[0] => CorrelacionId=01a27eca-fa6b-7540-917d-b4af58574d29 EventoId=01a27eca-fa7f-7817-aca8-3db249198818 Evento 01a27eca-fa7f-7817-aca8-3db249198818 (DocumentoRecibido) publicado en documentos.recibidos desde la bandeja de salida
[clasificador] 12:19:21.773 info: Expedientes.Clasificador.ClasificadorPorReglas[0] => CorrelacionId=01a27eca-fa6b-7540-917d-b4af58574d29 EventoId=01a27eca-fa7f-7817-aca8-3db249198818 Tema=documentos.recibidos Offset=0 Herramienta buscar_cliente_por_nif ejecutada (paso 1)
[buzon]        12:19:21.815 info: Expedientes.Buzon.RegistroTemas[0] => […] => CorrelacionId=01a27eca-fa6b-7540-917d-b4af58574d29 EventoId=7271666e-d2a0-8e97-9e60-0114de7887b6 Tema=documentos.clasificados Tema documentos.clasificados abierto con 0 eventos
[buzon]        12:19:21.817 info: Expedientes.Buzon.RegistroTemas[0] => […] => CorrelacionId=01a27eca-fa6b-7540-917d-b4af58574d29 EventoId=7271666e-d2a0-8e97-9e60-0114de7887b6 Tema=documentos.clasificados Tema documentos.clasificados: evento 7271666e-d2a0-8e97-9e60-0114de7887b6 (DocumentoClasificado) añadido en el offset 0
[clasificador] 12:19:21.821 info: Expedientes.Clasificador.ManejadorDocumentoRecibido[0] => CorrelacionId=01a27eca-fa6b-7540-917d-b4af58574d29 EventoId=01a27eca-fa7f-7817-aca8-3db249198818 Tema=documentos.recibidos Offset=0 Documento 01a27eca-fa7e-7dfe-87ea-2da66b5fe2ca clasificado como Factura con confianza 0.95 (umbral 0.75); cliente C-001, fecha límite (null), 1 herramientas; revisión humana: False
[avisos]       12:19:21.869 info: Expedientes.Avisos.AvisoRevisionHumana[0] => CorrelacionId=01a27eca-fa6b-7540-917d-b4af58574d29 EventoId=7271666e-d2a0-8e97-9e60-0114de7887b6 Tema=documentos.clasificados Offset=0 Documento 01a27eca-fa7e-7dfe-87ea-2da66b5fe2ca clasificado sin necesidad de revisión: no hay aviso
[ingesta]      12:19:22.202 info: Expedientes.Ingesta.ProyeccionClasificados[0] => CorrelacionId=01a27eca-fa6b-7540-917d-b4af58574d29 EventoId=7271666e-d2a0-8e97-9e60-0114de7887b6 Tema=documentos.clasificados Offset=0 Documento 01a27eca-fa7e-7dfe-87ea-2da66b5fe2ca pasa a Clasificado
```

Qué se ve:

- El mismo `CorrelacionId` en los cuatro procesos, desde la petición HTTP hasta la proyección.
- La ingesta responde 202 y el evento sale después desde la bandeja de salida.
- El `DocumentoClasificado` (`7271666e-…`) tiene un Id derivado del `DocumentoRecibido`: si el
  clasificador reintentara, el buzón lo reconocería como duplicado.
- La herramienta queda en el log en Information sin el NIF ni el nombre del cliente; el detalle completo
  solo sale en Debug.

Y el aviso del documento ambiguo, en el proceso de avisos:

```text
12:19:21.904 warn: Expedientes.Avisos.RegistroAvisos[0] => CorrelacionId=01a27eca-fb11-7632-9184-8dff150040dd EventoId=24dcd49b-ec99-83a8-bd71-a43f7fd37786 Tema=documentos.clasificados Offset=2 AVISO RevisionHumana documento 01a27eca-fb12-7c2d-8afc-fa4b6f577cf7: Confianza 0,41 por debajo del umbral 0,75. (categoría NotificacionSeguridadSocial, confianza 0.41)
```
