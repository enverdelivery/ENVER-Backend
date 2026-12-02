# Especificación 011 — Reportes e historial de mediación

**v0.1.1 · MVP autorizado para implementación local.** No autoriza publicación ni activación operativa. [Constitución](../../.specify/memory/constitution.md).

## 1. Propósito, alcance y actores — RPT-01

- **Observado:** `SeguimientoScreen.kt` y `PedidoFlowHost.kt:38–114` permiten reportar en el flujo del **solicitante** (seguimiento, llegada, recepción). `ReporteScreen.kt` pide categoría y descripción y permite una imagen; `PedidoSolicitanteModels.kt` (FT-10 R15) da las categorías y límite. `PerfilScreen.kt:751–756` muestra Historial de Mediación como **Próximamente**, sin estados ni flujo de resolución. `DemoPedidoRepository` guarda una marca por pedido; el repo REAL no envía. FT-10 independiente no disponible; FT-05 original no define mediación. No se encontró flujo equivalente de reportes del Rescatista.
- **Confirmado para el MVP:** el dueño activo con un `rescuerId` asignado crea en `Aceptado`, `En camino`, `Llegué` o `Esperando confirmación`. No se permiten nuevas altas en `Publicado` o `Cancelado`; admitir nuevas altas en `Completado` queda pendiente (ampliaría la ventana después de confirmar entrega y coexistiría con Ratings, sin cambiar su permiso). El autor activo consulta su reporte aunque el pedido cambie de estado; ser contraparte no concede acceso al texto o evidencia.
- No workflow de tickets/mediadores, estados de disputa, asignaciones, comentarios, filtros, notificaciones, adjudicación, cambios de estado ni admin. La interfaz puede decir «Enviado» ante confirmación sin persistir un estado ficticio. No inventar cancelación tras Accept del demo.

## 2. Contrato HTTP — RPT-02

| Método y ruta | Solicitud | Éxito |
|---|---|---|
| `POST /api/v1/orders/{id}/reports` | Bearer normal; `{ "category": "Otro motivo", "description": "Descripción de ejemplo", "mediaId": null }` | `201` con detalle y `Location: /api/v1/reports/{id}` del reporte; replay `200` sin nueva escritura |
| `GET /api/v1/users/me/reports` | Bearer normal; sin cuerpo; `limit` 1–50 (20), `cursor` opcional | `200 { items: ReportSummary[], nextCursor: string|null }` |
| `GET /api/v1/reports/{id}` | Bearer normal; sin cuerpo ni query | `200 ReportDetail`, sólo autor |

`ReportSummary`: `id`, `orderId`, `category`, `createdAt` UTC ISO 8601. `ReportDetail`: mismo resumen más `description` y `imageUrl` (HTTPS de corto plazo o `null`); no devolver autor, asignado, correo, teléfono, `mediaId`, notas de Order, metadatos ni clave S3. `description` siempre string en emisión normal; el campo admite `null` sólo para una fila histórica sanitizada por [014](../014-account-deletion/spec.md). El historial no firma evidencias y no lista reportes de otros. Cursor keyset por `(createdAt DESC, _id DESC)`, autenticado y ligado a `sub` y ámbito exclusivo Reports, incompatible con cursores Orders. Página vacía con cursor `null`. Sin filtros ni parámetros duplicados.

## 3. Validaciones — RPT-03

UUID formato D no vacío según reglas 006; no permitir query en POST. Objeto `application/json` UTF-8 de hasta 4 KiB sin compresión, profundidad 4; nombres exactos, no extra/duplicados/comments/trailing commas/otros tipos. `category`, `description` obligatorios y string. Categorías exactas de `CategoriasReporte.OPCIONES`, sin alias ni otras categorías:

1. `Llegó demasiado tarde`
2. `Producto incorrecto o en mal estado`
3. `Producto incompleto`
4. `No recibí mi pedido`
5. `Problema o conducta inapropiada`
6. `Otro motivo`

Descripción: normalizar CRLF/CR a LF, recortar extremos, 1–280 unidades UTF-16 (paridad Kotlin), no controles salvo LF ni caracteres bidi de formato, sin truncar. Evidencia opcional: `mediaId` omitido o `null` equivale a ninguna, o UUID válido del propio autor. Prohibido URI local, bytes, filename, URL externa o multipart en esta ruta. Usar [008](../008-media/spec.md) tal como compone presign→S3 y asociación comprobada; metadata JPEG/PNG, 1 byte–5 MiB, no prueba de contenido, EXIF o moderación. Android no envía Bearer a S3.

## 4. Permisos, concurrencia y replay — RPT-04

Cuenta activa de `sub`; buscar pedido por dueño, no por visibilidad del feed, y detalle/historial por autor. Inexistente, no propio o media inexistente/ajena: ocultación `404`; sin permitir deducir otro reporte. Mongo guarda UUID de servidor, pedido, autor, asignado observado para clasificación interna de historial compartido, categoría, descripción, `mediaId?` y fecha. Un reporte por `(orderId, authorId)` (marca de UI por pedido; no edición). Misma representación normalizada → `200`; distinta → `409 report_already_exists`, incluso tras avanzar. No pedir Idempotency-Key: la relación es la identidad natural. Una fila redacted (`description:null`, sólo 014) no puede reponer contenido ni emparejar un reenvío: toda nueva presentación de esa relación devuelve `409`.

La creación nueva se admite bajo lectura confirmada del pedido en estado permitido inmediatamente antes de insertar, tras verificar la evidencia; un cierre posterior a esa observación no invalida el reporte ya admitido. No se bloquea ni modifica Delivery; race con 014 será cercada antes de habilitar purge. El índice único elige un ganador; pérdida de ACK: leer por relación y resolver bajo presupuesto, `503` si no se prueba. Reintentar con misma descripción normalizada y mismo `mediaId`; nunca reservar otro ante ACK incierto. La promoción final condicional de 008 usa el mismo destino por ID, con marca separada por propósito; un medio no puede quedar vinculado a reporte y pedido. S3 y Mongo no son una transacción: una copia sin referencia puede quedar privada y sin firma; no se declara reportado hasta confirmar Mongo.

Ante estado incompatible o fallo de preparación de evidencia, releer una vez por relación: si se confirma un ganador, aplicar replay `200/409`; si se confirma ausencia, conservar el error original; si no puede determinarse, `503`. Los adjuntos se ejercitan sólo con composición de prueba local: sin acreditación remota de copia sin sobrescritura no se habilitan; solicitar un adjunto con la composición deshabilitada devuelve `503` si no hay un ganador confirmado, nunca un alta sin la imagen solicitada.

## 5. Errores y privacidad — RPT-05

`ProblemDetails` con `code`, `traceId`, campos estáticos y `no-store`: `400 validation_failed`; `413 payload_too_large`; `415 unsupported_media_type`; `401` ausente/inválido/revocado; `403` cuenta autenticada inactiva; `404 not_found` (ocultación anterior); `409 order_state_conflict`, `report_already_exists` o `media_not_usable` (reserva propia no utilizable); `503 temporarily_unavailable` para dependencias/ACK inciertos. Si sólo falla la firma de lectura, conservar resultado confirmado con `imageUrl:null` si hay presupuesto. Un 403 del SDK no es «no existe»; si la dependencia no permite decidir, `503`.

`Cache-Control: no-store` en las tres rutas, incluidos `201`, reenvíos `200` y respuestas con URLs firmadas. `Authentication.Normal` precede a la validación del cuerpo del controlador; no se cambia el pipeline global. Si un reporte tiene adjunto pero su marca final no se puede verificar, no se firma ni se presenta como una mera falla de firma: el detalle devuelve `503`.

Sólo tipo de acción, outcome, latencia y traceId en observabilidad. Sin texto, ensayo con datos reales, imágenes, IDs de participantes, cursores ni URLs firmadas en logs; las evidencias no se sirven en el feed. No ofrecer el flujo real con transporte no calificado para texto y evidencia sensible.

## 6. Aceptación, compatibilidad e impacto móvil

- **AC-RPT-01:** sólo solicitante activo en estados definidos crea; categorías exactas y cuerpo estricto; 404 ajeno, sin transición de Order.
- **AC-RPT-02:** historial paginado y detalle propios, orden estable, cursor de otro ámbito/cuenta rechazado, sin acceso de contraparte/tercero.
- **AC-RPT-03:** sin evidencia y con evidencia propia; no reuso cruzado 006/011, no fuga de firma, S3/Mongo incierto sin éxito falso, una fila concurrente y replay estable.
- **Compatibilidad/riesgo:** nuevo collection/índices; no campos nuevos en `OrderDocument` ni cambios wire 005–010. Un medio abandonado queda privado para tratamiento de retención/014, nunca se lista por objeto. Móvil futuro: abrir Historial desde Perfil, mantener el `mediaId` y reaccionar a confirmación HTTP, no navegar con éxito demo ni mostrar backlog de estados inventados.

Ejemplo de historial vacío: `{"items":[],"nextCursor":null}`. Mientras no se habiliten adjuntos, el flujo móvil del MVP sólo debe enviar `mediaId:null` u omitirlo; ante `503` no mostrar «Enviado» y repetir con el mismo contenido. No se verificó Android.
