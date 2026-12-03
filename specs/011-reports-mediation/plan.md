# Plan 011 — Reportes e historial de mediación

**v0.1.1 · MVP local autorizado.** [Spec](spec.md) · [Tareas](task.md). 008 es dependencia técnica sólo para adjuntos; 013/012 no bloquean el incremento local de 011.

## 1. Diseño, archivos y riesgos

MVC y `AuthenticationPolicies.Normal`, cuenta activa de `OrderService`, lectura `IOrderStore.FindOwnedAsync`, `RequestBudget`, `ApiProblemDetails`, `TimeProvider`, `OrderInput.TryId`; patrón de Rating para insert único/reconciliación y de `OrderCursor` para HMAC. No introducir otra base, sistema de upload o operador de mediación.

| Archivo bajo `Enver.API/` | Cambio | Razón | Riesgo / control |
|---|---|---|---|
| `Controllers/ReportsController.cs` (crear) | Tres rutas, body acotado/de tamaño cero, mapping | Mantener controllers actuales | Validar tabla de rutas y precedencia Auth |
| `Features/Reports/ReportContracts.cs`, `ReportInput.cs`, `ReportCursor.cs` (crear) | Proyecciones, validación y cursor con derivación HMAC `enver:reports:cursor:v1`, obtenido de la raíz existente | Aislar JSON y scopes | No reutilizar tag Orders ni imponer cambios a `OrderCursor` |
| `Features/Reports/ReportService.cs`, `IReportStore.cs` (crear) | Propiedad, elegibilidad de estado, replay y lectura acotada | Una política explícita | No cargar media/orden ajena ni ampliar visibilidad |
| `Infrastructure/MongoDB/MongoReportStore.cs`, `ReportDocument.cs` (crear) | `reports`; `_id` UUID, `report_relation` único `(orderId,authorId)`, `report_history` `(authorId,createdAt desc,_id desc)`, índice único parcial `mediaId` BSON Binary para adjuntos | Consultas keyset/relación; escritura con mayoría y journal, lectura en primario con mayoría | Validar BSON y fixture de dos hosts; índice de asignado sólo en 014 si necesario |
| `Features/Media/OrderMediaService.cs` (modificar), `Features/Media/ReportEvidenceService.cs` (crear) | Mantener firma/algoritmo de Orders; extraer helper interno de preparación y soporte de marca Report distinto; firma de un adjunto sólo tras filtro de reporte | Un único upload, misma reserva y mismo destino `orders/{mediaId}` histórico; sin nuevos permisos ni prefijos en este incremento | Mantener bytes exactos de marca `v1` existente; comparar siempre marca, no firmar sólo por `mediaId` devuelto por el cliente |
| `Composition/ReportsServiceCollectionExtensions.cs` (crear), `Program.cs` (modificar) | Registrar módulo, cursor, puertos | Mantener composición modular | Sin modificar orden del pipeline, Auth, options/pins o permisos |

## 2. Asociación y recuperación — PLD-RPT-01

Primero buscar coincidencia de relación y verificar propietario; si no existe, confirmar estado/asignación, validar reserva y preparar evidencia; volver a verificar estado antes del insert majority. Usar `IOrderMediaReservations`, `IOrderMediaStorage`, solo claves generadas por backend, HEAD/ETag/versión y `CopyIfAbsent` de 008. Marca de destino para Report con dominio distinto (`report:v1`), `orderId`, autor y digest de representación normalizada; no persistir blobs/digest innecesario del texto en Mongo. Para firmar detalle comprobar metadata final/marca de esa fila (incluido replay); si falla/opaco, no firmar. Una copia para otro propósito o payload nunca se usa como éxito; el mismo objeto final condicional y los dos índices impiden vínculo doble con escritores soportados. No recuperar un huérfano reescribiendo una marca ni borrar como compensación ante commit desconocido. Un huérfano privado queda inventariable desde la reserva para 014. Comprobar que el SDK contratado/fixtures respetan destino sin overwrite; si no se acredita, no habilitar evidencia. La forma de presign/read de Orders y los objetos existentes se conservan.

Crear/verificar índices en la primera alta elegible local, antes de releer el pedido y fuera del insert; no cambiar el arranque de otros módulos. Ante conflicto de estado o error de preparación, releer una vez por relación y aplicar RPT-04. `Authentication.Normal` actúa antes del parser local; todas las respuestas llevan `no-store`. El adaptador de evidencia sólo se compone con fixtures locales hasta acreditar la exclusión remota. La marca `report:v1` emplea una derivación HMAC separada sobre los campos canónicos; no exponer el texto ni su hash sin clave en metadatos. Antes de activarla, definir la continuidad de la clave de verificación de las marcas existentes.

## 3. Pruebas por endpoint y entrega

| Endpoint | Unit | Security | Integration |
|---|---|---|---|
| POST | parser/formato, estados, normalización, outcomes/replay | 401/revocación, UUID, otro dueño/asignado, `413/415`, JSON/extra/duplicado, ajeno media, no echo | HTTP + Mongo de 009; S3 puerto fake usando patrón `OrderMediaHttpTests`; dos hosts/ACK, carrera attachment Order–Report y Report–Report |
| GET historial | límites, cursor estable y scope | 401, cuerpo/query inválidos, cursor alterado/ajeno/Orders, no descripción/URL | Página vacía/misma fecha, nextCursor y sin cruces de autor tras transición |
| GET detalle | proyección, redacted y fallback firma | 401, UUID, ajeno incl. asignado, rechazo de URI, logs/PII | HTTP real con Mongo, 404 ajeno, firma sólo del medio verificado y sin firma si falta |

Usar `ReportTests.cs`, `ReportsAuthenticationTests.cs`, `ReportIntegrationTests.cs` en proyectos existentes; conservar regresión Orders/Delivery/Media y formato previo de marcadores S3. Prueba del SDK local con valores sintéticos, no AWS. Móvil futuro recibe contrato del picker y estados vacío/error/success, más mapping de `ReporteScreen` a Perfil. Permisos y retención operativos aparte. No modificar CI.
