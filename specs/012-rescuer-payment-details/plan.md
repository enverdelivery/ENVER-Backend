# Plan 012 — Datos de pago del Rescatista

**v0.1.0 · Borrador para revisión.** [Spec](spec.md) · [Tareas](task.md). Segundo incremento; no autoriza cambios técnicos.

## 1. Diseño técnico y reutilización

Usar MVC, DI, Bearer normal, `ValidatedJwtIdentity`, lookup de cuenta del `IUserStore`/`OrderService`, `IOrderStore` (lectura propia), `RequestBudget`, helpers de errores y cliente Mongo. No alterar `UsersController`, `OrdersController`, el perfil, 010 ni el arranque de esas operaciones. Controller de dos ámbitos, servicio de aplicación y puerto pequeño de datos bancarios. Nada de SDK bancario.

| Archivo futuro bajo `Enver.API/` | Cambio | Razón | Riesgo / control |
|---|---|---|---|
| `Controllers/RescuerPaymentDetailsController.cs` (crear) | Cuatro nombres exactos, parser acotado de PUT / cero bytes en otras acciones | Evitar tocar 005/006 | Rutas ambiguas o logging MVC; atribuir mapping sólo a endpoints nuevos |
| `Features/Users/Contracts/RescuerPaymentDetailsContracts.cs`, `Features/Users/Validation/RescuerPaymentDetailsInput.cs` (crear) | PUT, DTO propios enmascarados y DTO de Order separados; checksum y normalización | Evitar proyecciones accidentales | DTO de persistence nunca entra en serializer web |
| `Features/Users/Application/RescuerPaymentDetailsService.cs`, `IRescuerPaymentDetailsStore.cs` (crear, misma carpeta) | Orquestar activo, dueño/estado, minimizar y leer/escribir bajo presupuesto | Una frontera de permisos | No devolver el par hasta autorización completa; no logging de excepciones con datos |
| `Infrastructure/MongoDB/MongoRescuerPaymentDetailsStore.cs`, `RescuerPaymentDetailsDocument.cs` (crear, misma carpeta) | `rescuerPaymentDetails`, `_id` UUID Standard = `userId`, ciphertext autenticado, `keyVersion`, nonce/tag; índice único `_id`, sin secundarios | CRUD puntual y delete por `_id` en 014 | Majority/Primary, upsert único; rotar sin fallback en claro; no guardar historia/clabeLast4 |
| `Infrastructure/Security/PaymentDetailsProtector.cs` (crear) | AES-GCM del framework; proveedor de material separado con versión; asociar `userId` y versión (AAD), llaves de test sintéticas | Defensa en profundidad sin librería nueva | Gate de custodia/rotación; no cambios en materializador/Secrets/IAM ahora |
| `Composition/UsersServiceCollectionExtensions.cs` (modificar) | DI focalizada, sin habilitar exposición con configuración insegura | Mantener 005/010 intactos | Config/llave no disponible => rutas nuevas `503` sin romper las actuales |

## 2. Lectura, escrituras y purge

Own GET: leer por `sub`, descifrar, proyectar últimos 4, descartar representación no necesaria. PUT: validar, autorizar, cifrar y reemplazar documento completo en una mutación; para replay en incertidumbre sólo confirmar par normalizado del estado actual o responder `503` si no se acredita. No exigir idempotency header ni fe de entrega de transferencia. Order GET: leer pedido estrictamente propio y estado permitido, resolver asignado activo y par actual en lectura Mongo consistente (snapshot/primario y presupuesto del servicio), no usar feed ni fallbacks de perfil; si se pierde certeza antes de emitir, no revelar. DELETE: ausencia confirmada, sin ampliar a otras colecciones. [014](../014-account-deletion/spec.md) coordina borrado privado puntual; no necesita descifrar ni escanear, y no se guarda copia en el historial del pedido.

## 3. Matriz de pruebas y entrega

| Operación | Unit | Security | Integration HTTP con Mongo |
|---|---|---|---|
| GET propio | proyección enmascarada y missing | Bearer, aislamiento, body/query, no-store/log | PUT → GET sólo masked; otro usuario nunca ve documento |
| PUT propio | normalización, 40 escalares, vectores sintéticos checksum, ceros, invalids | tipo numérico, Unicode dígitos, null, extras/duplicado, JSON inválido, tamaños/charset, 401 | upserts concurrentes, par atómico, ciphertext, ACK y fallo de llave |
| DELETE propio | mapping ausencia/indeterminado | 401, body (incluido chunked), ID/actor extra | PUT/DELETE en carrera, replay `204`, ausencia verificada |
| GET por Order | matriz de estado/actor/asignado y corte al completar | UUID inválido, IDOR, desconocido vs otro, no logging ni cache | `Order` real de fixtures, cambio de estado, datos actuales, cuenta inactiva, carrera con retiro |

Crear `RescuerPaymentDetailsTests.cs`, `RescuerPaymentDetailsSecurityTests.cs` e `RescuerPaymentDetailsIntegrationTests.cs` en los tres proyectos existentes; reutilizar harnesses de Users y Orders. Validar con KeyStore móvil sólo en futura integración; en modo real no persistir la CLABE de la contraparte, no copiar automáticamente, y marcar clipboard sensible cuando el usuario elija copiar. Entregar segundo tras 013, sin dependencia de 011. Restore locked, build/tests focalizados y regresiones 005/006/007/010 sólo con autorización; CI existente. Cifrado/versión de llaves de entorno y TLS E2E son puertas de entrega real, no tareas cloud en este diseño.
