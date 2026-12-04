# Especificación 015 — AI Content Moderation

**v0.1.0 · Borrador para revisión · Solo diseño.** Rige la [constitución](../../.specify/memory/constitution.md). [Plan](plan.md) · [Tareas](task.md). No autoriza implementación, pruebas ni cambios cloud. Línea base leída: `65301218e49b76eab19f81884705bb3029a296e9`.

## 1. Propósito y alcance — MOD-01

El backend decide si puede publicar un pedido nuevo: siempre evalúa el texto y, si hay `mediaId`, también la imagen. Android sólo llama a ENVER. Quedan fuera recomendaciones, chatbot, generación, embeddings, clasificación o scoring de usuarios, notificaciones IA, comportamiento, moderación retroactiva y edición posterior de contenido. No se añade revisión humana ni trabajo en segundo plano al MVP.

| Fuente real | Exposición actual | Decisión propuesta |
| --- | --- | --- |
| `orderTitle` → `OrderDraft.Title` → `title` | Feed y detalle | Evaluar texto normalizado. |
| `specialInstructions` | Detalle exclusivo de participantes | Evaluar si tiene valor, por alcance explícito. No ampliar visibilidad. |
| `requesterName` | Texto libre del perfil/cuenta, proyectado en feed | Evaluar sólo el nombre exacto que se mostrará en ese pedido; no inspeccionar ni clasificar al usuario. No enviar otros datos de perfil. |
| `selectedCategory`, `deliveryTime`, `status`, `cost` | Literales de servidor o importe validado | No enviar a IA: no son texto libre. |
| Ubicación (`locationDetail`, etiquetas, coordenadas); `locationSearch` | Ubicación sólo para participantes; búsqueda descartada | Excluir de IA por privacidad. No ampliar campos enviados si cambia una proyección sin revisar la política. |
| `mediaId` | Referencia opcional; la lectura conserva su autorización actual | Evaluar el JPEG/PNG exacto que quedaría asociado. No analizar URI, nombre de archivo ni objetos aportados por URL. |

El «feed público» es el feed de pedidos publicados para cuentas autenticadas, no acceso anónimo. Fuentes: `OrderInput`, `OrderService.CreateAsync`, `OrderFeedItem`, `OrderDetail.From` y `OrderMediaService`; ver [006](../006-orders/spec.md), [007](../007-delivery/spec.md) y [008](../008-media/spec.md).

## 2. Publicación y evidencia — MOD-02

**Una sola arquitectura:** recibo privado de moderación en colección Mongo separada `orderModerationReceipts`, con clave única `(ownerId, createKey)`. No se añaden estados a `Order` ni se guarda un veredicto genérico en Media: la decisión corresponde a la intención de Create, al texto exacto, a la imagen exacta y a una versión de política.

| Estado interno del recibo | Significado |
| --- | --- |
| `pending` | Validación en curso, diferida o no confirmada. Puede reintentarse por el mismo POST. No hay pedido visible ni ID de pedido público. |
| `rejected` | Infracción confirmada por la política. Terminal para esa clave; replay idéntico reproduce el rechazo sin consultar proveedores. No hay pedido. |
| `approved` | Texto y, si corresponde, imagen confirmados; el mismo commit inserta el pedido `Publicado` y vincula su ID al recibo. Sin aprobación separada antes del commit. |

Ninguna lista, detalle, firma de URL ni acción de negocio puede tratar un recibo como pedido. Los pedidos preexistentes conservan su estado y contrato; no se les atribuye una aprobación que no tuvieron. El backend usa Bedrock Guardrails para texto y Rekognition para la imagen, pero deriva y aplica el resultado final según política ENVER. `unavailable` es un resultado operativo, no `rejected` ni un estado adicional de Order.

## 3. Contrato HTTP propuesto — MOD-03

No se añaden rutas. Se conserva `POST /api/v1/orders`, Bearer normal/cuenta activa, JSON actual, `Idempotency-Key` único UUID D no vacío, `201 OrderDetail` + `Location` al crear y `200 OrderDetail` para replay confirmado. No `202`, endpoint de progreso ni cambio en DTO de éxito. Presign y PUT de Media conservan método, JSON/bytes, MIME, tamaños, expiración y respuestas.

| HTTP | `code` | Condición y acción Android |
| --- | --- | --- |
| 422 | `content_rejected` **nuevo** | Rechazo confirmado. Mensaje seguro: «No pudimos publicar este contenido. Revísalo antes de volver a enviarlo». Editar y confirmar una nueva intención con otra clave. Si se quiere conservar una foto ya vinculada a un intento rechazado, requiere nueva reserva y subida; no reutilizar el adjunto final del intento anterior. |
| 503 | `temporarily_unavailable` existente | Evaluación en curso, presupuesto agotado, configuración no admitida, fallo del proveedor o commit incierto. Mostrar «No pudimos confirmar la publicación». Reintentar con backoff acotado, mismo payload y clave; no prometer trabajo en segundo plano. |
| 404 | `not_found` existente | No hay reserva visible del actor; no distinguir ajena de ausente. Revisar adjunto. |
| 409 | `media_not_usable` existente | Reserva propia sin subida confirmada, vencida sin final utilizable, formato efectivamente inválido o adjunto incompatible con la intención. Completar la misma subida si todavía es admisible; sustituir `mediaId` requiere otra clave. No mapear un `403` S3 ambiguo a «no cargada». |
| 409 | `idempotency_conflict` existente | Misma clave, fingerprint normalizado distinto. No forzar duplicados; resolver la intención original. |
| 400 / 401 / 403 / 413 / 415 | Códigos actuales de Orders/Auth | Sin cambios en validación, cuenta, token, tamaño y tipo de JSON. |
| 500 | `internal_error` existente | Defecto inesperado. No declarar fallo o éxito de una escritura incierta; conservar la clave para conciliar. |

Patrón actual: `application/problem+json`, `code`, `traceId` y textos estáticos; `OrdersController` ya mapea errores por resultado, y `ApiProblemDetails` no ofrece `422` en su writer genérico actual. La única extensión propuesta es mapear el `422` de Create localmente con el mismo formato y `Cache-Control: no-store`; no exponer reglas, nombres AWS, campos detectados, labels ni confianza en la respuesta.

## 4. Idempotencia, privacidad y activación — MOD-04 a MOD-06

- **MOD-04:** conservar el fingerprint normalizado de Create y su semántica. Consultar primero el pedido confirmado y después el recibo; jamás volver a moderar un replay confirmado. Reusar evidencia parcial sólo si coincide con el contenido que se publicaría, política y versión del objeto. Un error no autoriza otra escritura ni otro `mediaId` con la misma clave. La unidad de consistencia es el commit Mongo, no la llamada AWS.
- **MOD-05:** sólo metadatos mínimos: estado, fuente de evaluación, código interno grueso, confianza de imagen si justificada, UTC, versión de política, identificadores privados para vinculación y control de concurrencia. No duplicar borradores ni guardar imágenes, texto íntegro, resultados completos o fragmentos del proveedor en el recibo. El Order aprobado conserva únicamente los campos de negocio actuales. S3 privado, acceso mínimo y ninguna credencial AWS en móvil.
- **MOD-06:** `AiModeration.Enabled=false` en el binario futuro **pausa nuevas publicaciones** (`503`, sin invocar IA); conserva lecturas, flujos existentes y replays definitivos. `true` exige configuración y dependencias aprobadas y veredicto positivo; campo ausente, incoherencia o fallo no permiten bypass. No confundir el flag futuro con el backend actual, que todavía publica sin Spec 015. Android mantiene el formulario/clave durante una incertidumbre y actualiza su UI sólo con `201`/`200` confirmado.

## 5. Criterios de aceptación

- **AC-MOD-01:** para nuevos pedidos sólo existe `Publicado` tras aprobar todos los componentes requeridos. Sin foto se llama sólo a texto; un rechazo de texto no llama a imagen. Feed, detalle y acciones jamás ven pendientes/rechazados.
- **AC-MOD-02:** tabla HTTP y autorización completas; Mobile no recibe credenciales, taxonomías ni datos de auditoría. Rutas y DTOs de éxito previos permanecen compatibles.
- **AC-MOD-03:** replay, carrera entre dos instancias y ACK perdido dejan a lo sumo un pedido. Approval de una referencia mutable, snapshot distinto o política obsoleta no publica.
- **AC-MOD-04:** fail-closed demostrado ante error, timeout, flag apagado y desfase de instancia; rollback no reactiva Create sin control. El cambio no degrada lectura ni la continuación de Delivery.
- **AC-MOD-05:** bucket privado, scopes mínimos, auditoría sin payloads; borrado de cuenta y restore no reintroducen recibos, objetos o decisiones del titular.
