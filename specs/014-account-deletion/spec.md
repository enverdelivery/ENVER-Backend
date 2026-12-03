# Especificación 014 — Eliminación de cuenta y purga de datos personales

**v0.2.0 · Contrato síncrono aprobado; implementación incremental local.** [Constitución](../../.specify/memory/constitution.md). No autoriza habilitación ni acceso DEV.

## 1. Propósito, alcance y actores — DELACC-01

- **Observado:** `PerfilScreen.kt:799–821,953–1001` y `EliminarCuentaLogic.kt:45–101` tienen confirmación y un retorno honesto «no disponible»; `SecurityEliminarCuentaTest.kt` (FT-09 T-D3) verifica que no finja borrar. FT-09 independiente no disponible; FT-05 base sólo presenta Perfil. `UsersController.cs` no tiene DELETE. Logout 002 sólo revoca el token y no es borrado.
- **Confirmado:** el titular elimina su cuenta; purge híbrido: borrar datos exclusivos y desidentificar historial compartido sin quitarlo a la contraparte. No recuperar contraseña, cancelar pedidos asignados, gestionar disputas, borrar por administración, ofrecer exportación, crear nuevos roles ni introducir plataforma de colas. Sin nuevo endpoint de estado.
- **Confirmado:** rechazar el inicio mientras tenga entregas en curso **como cualquiera de los dos actores** (`Aceptado`, `En camino`, `Llegué`, `Esperando confirmación`). `Publicado` sin asignado no bloquea. No se cancela ni se fuerza a terminal.

## 2. Contrato HTTP y estados — DELACC-02

`DELETE /api/v1/users/me`: sólo Bearer; **cero bytes** incluso en chunked, sin query ni selector de cuenta. Identidad de `ValidatedJwtIdentity.Subject`. Requiere cuenta activa, autoridad/revocación normales y Login reciente (`iat` validado, máx. 5 min con tolerancia JWT existente). No recibe contraseña ni usa claves de idempotencia.

| HTTP | Condición / respuesta |
|---|---|
| `204` | Cero bytes y `no-store`, sólo cuando la solicitud confirma todo el purge requerido. |
| `400` | `validation_failed` por query o cuerpo inesperado (un byte basta; no parsear JSON). |
| `401` | Auth inválido/vencido/revocado, o sujeto ya eliminado/inexistente. No se distingue «terminó» de «no autenticado» por Internet. |
| `403` | Cuenta deshabilitada o `reauthentication_required` si el token no es reciente. |
| `409` | `active_delivery_conflict`: la cuenta activa tiene entrega no terminal. No enumerar órdenes. No hay cierre parcial en este caso. |
| `503` | `temporarily_unavailable`: seguridad, dependencias o finalización no confirmables. No confirma borrado ni que la cuenta siga activa. |

`ProblemDetails` incluye `code`, `traceId` y detalle fijo, sin ecos ni PII. Sin worker, cola, job ni endpoint de progreso. Las operaciones de purge deben poder repetirse sin recrear datos. Tras el cierre confirmado, los JWT del sujeto no son utilizables; un nuevo registro usa otro UUID. En integración móvil futura, limpiar estado local tras `204`; un `401` no confirma borrado. El primer bloque no ejecuta purge desde HTTP mientras falten etapas y guardas.

## 3. Política de datos — DELACC-03

| Store | Dato relacionado observado o identificado como futuro | Acción propuesta |
|---|---|---|
| Mongo | `users` (ID, nombre, email normalizado, hash, estado), `userProfiles` (nombre/teléfono/modo); `rescuerPaymentDetails` 012 | Eliminar perfil y preferencias, documento bancario cifrado y, al cerrar, cuenta/hash/email. |
| Mongo | `rescuerEligibility`, `rescuerEligibilityEvents` por usuario/revisión | Bloquear recreación y borrar grant/eventos privados; no inventar excepción de retención. |
| Mongo | `orders`, snapshots, `delivery.*.actorId`, location, Media, huellas y claves | Borrar si es propio, `Publicado`, sin asignado ni evidencia de relación compartida. Las relaciones compartidas conservan historial mínimo según §4. No borrar por titular en bloque ni destruir ante relaciones ambiguas. |
| Mongo | `ratings` por pedido/autor/destinatario, `reports` 011 (`authorId`, `rescuerId`, `orderId`, `mediaId`), `orderRewardUpdates` 013 (`_id.orderId`, sin ID de actor) | Ratings compartidos: conservar score/relación histórica, limpiar comentario. Reporte exclusivo: borrar; compartido: conservar estructura, anonimizar y retirar texto/evidencia afectados sin ampliar la visibilidad. Borrar recibos por pedido exclusivo purgado; en pedidos históricos, sólo retener si sigue siendo necesario y sin ampliar el contrato 013. |
| Mongo | `mediaReservations`, `mediaReservationQuotas` cuyo `_id` contiene `ownerId` | Inventariar reservas y asociaciones antes de borrar metadata; conservar sólo referencias operativas transitorias hasta confirmación S3. Eliminar reservas y cuotas del titular. |
| Valkey | Revocación por `jti` (no índice por sujeto), buckets HMAC de Auth por origen/email/cuenta y cuota de 010 seudonimizada | Dejar expirar marcadores revocados y cuotas conforme a sus TTL: no scan, no borrar otros actores/orígenes ni retirar deny entries. No conservar JWT ni nueva lista de `jti`; el cierre por sujeto niega también tokens no enumerados. No perpetuar cuotas de 014. |
| DynamoDB | `DynamoDbAuthenticationSecurityAuthority` usa item global `Id=authentication`, generación/estado/ventana; no fila por cuenta ni JWT | **No action**; respetar guardias normales de Auth. |
| S3 | `staging/orders/{owner}/{mediaId}.{ext}` y finales `orders/{mediaId}` de 008/011, incluidos huérfanos a partir de reservas | Borrar staging propio, imágenes/evidencias del titular y datos visuales vinculados a entregas/reportes redactados que no se puedan clasificar como no personales. Desvincular referencias antes de eliminar objeto; preservar objeto de contraparte sólo si no expone PII del borrado y no está sujeto a redacción; conservar el historial estructural, no una imagen dudosa. Confirmar ausencia efectiva de datos, no sólo delete marker. |
| Android / copias | Keystore/prefs, estado de cuenta y caché local; copias/recibos ajenos al runtime | Integración futura tras `204`. No prometer borrado de copias del receptor o backups. Gate de retención y reaplicación del purge antes de restaurar copias. |

## 4. Historial y compatibilidad BSON — DELACC-04

Para cada pedido compartido, reemplazar sólo las apariciones del UUID borrado por un UUID aleatorio **distinto por pedido/participante**, no resoluble a cuenta ni derivado de un dato personal. No usar UUID global (`Guid.Empty`) que colisione en índices. Aplicar el mismo reemplazo en `ownerId` o `rescuerId`, marcas Delivery, `ratings.authorId/recipientId` y participantes de reportes vinculados en una unidad transaccional; sin mapa permanente (el lote se reconoce por referencias antiguas ausentes y checkpoint confirmado). Mantener el ID, estado/cronología, importe, moneda y categorías de negocio. Para no conservar PII libre, reemplazar título por etiqueta neutra y vaciar instrucciones/ubicación/media redacted; `requesterName` sólo pasa a `Usuario eliminado` si se elimina el dueño, preservando nombre de contraparte cuando corresponda y no pertenezca al borrado. Eliminar comentario de rating y descripción/evidencia de mediación afectada; conservar autor superviviente para su propio historial, sin abrir acceso al contenido de otra persona. Un reporte del borrado no aparece en historial del superviviente. No copiar título/ubicación a otro store. Rotar clave/fingerprint de creación cuando el autor borrado produjo esa huella, manteniendo tipos y unicidad; 013 no altera el fingerprint anterior para cuentas no borradas.

No añadir estados 007 ni campos a `orders`, `users` o `ratings`. Conservar `OrderDocument` estricto, `requesterName` y `title` como strings no nulos, `OrderLocationDocument` presente con campos null, UUID BSON Standard y `delivery` opcional ya existente. Lectores actuales deben acreditar los mismos tipos; no afirmar compatibilidad con 006 estricto para documentos que ya tienen `delivery`. Una orden terminal preservada queda visible para el actor restante conforme a sus rutas previas, y no vuelve al feed. También prevenir exposición pendiente (antes de procesar lote): omitir `Publicado` de dueño cercado del feed y de las lecturas ajenas, usar redacción conservadora de proyección cuando un participante de un pedido compartido esté cercado, y no firmar evidencia o revelar datos bancarios relacionados. Si no se confirma el permiso seguro, no divulgar.

## 5. Concurrencia, seguridad y reanudación — DELACC-05

Antes de habilitar, la admisión de DELETE y las escrituras relevantes deben entrar en conflicto real en Mongo; una lectura previa de `Active` o un lock local no bastan. Si gana Accept, DELETE devuelve `409`; si gana DELETE, Accept no debe asignar ni Create/Report/Payment recrear datos. La implementación inicial sólo consulta precondiciones; no concede autorización de escritura. Propuesta mínima y límites en el [plan](plan.md). No hay confirmación si faltan datos por purgar o puede haber escrituras posteriores; los controles de seguridad con TTL se conservan conforme a su horizonte.

## 6. Criterios e impacto

- **AC-DELACC-01:** inicio/replay correctos, `401/403/409/503`, nunca borrar por ID aportado, cierre de todos los JWT del sujeto en ambas réplicas y ninguna ruta nueva de admin/status.
- **AC-DELACC-02:** purge verificable por matriz con sujetos sintéticos; pedidos exclusivos desaparecen, compartidos preservan historial restante sin PII/UUID original; no ACL/estado/cuenta de otro usuario afectado.
- **AC-DELACC-03:** dos hosts, carreras con Accept y demás escritores, ACK incierto, reintento, Valkey indisponible y S3 versionado/403/operación tardía; sin `204` si no se puede verificar la conclusión.
- **AC-DELACC-04:** 29 contratos previos intactos para cuentas no afectadas, lectores BSON actuales y registros históricos legibles, redacción sin fuga y sin escritores legacy durante la habilitación. Android queda fuera del incremento.
- **Riesgo:** una copia no coordinada o una versión antigua pueden revivir datos; inventario incompleto de S3, backups/retención o permisos impide calificar purge. No confundir anonimización de los registros activos con anonimato frente a cualquier fuente externa.
