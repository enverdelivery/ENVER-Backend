# Tareas 013 — Aumento de recompensa del pedido

**Implementación y gate local verificados.** [Spec](spec.md) · [Plan](plan.md). SDK fijado no disponible localmente; CI remoto no ejecutado.

- [x] **T-RWD-001 — Contrato:** formalizar ruta, `incremento`, header, `200` y mapping de conflictos (AC-RWD-01).
- [x] **T-RWD-002 — Parser:** cubrir gramática compartida, topes de request y normalización del delta sin cambiar Create; depende de 001 (AC-RWD-01/03).
- [x] **T-RWD-003 — Persistencia:** nuevo recibo Mongo/índice, sesión, CAS y transacción; depende de 001 (AC-RWD-02/03).
- [x] **T-RWD-004 — Autorización:** cuenta activa y lectura estrictamente por dueño, precedencia `404`; depende de 001 (AC-RWD-01).
- [x] **T-RWD-005 — Servicio:** cálculo, replay previa autorización, reconciliación acotada; depende de 002–004 (AC-RWD-01/02).
- [x] **T-RWD-006 — HTTP/DI:** controller y composición sin cambiar rutas previas; depende de 005 (AC-RWD-01/03).
- [x] **T-RWD-007 — Unit:** validar importes, estados, límites y resultados de replay (AC-RWD-01/02).
- [x] **T-RWD-008 — Security:** Bearer, ownership/ocultación, entradas malformadas y no exposición (AC-RWD-01).
- [x] **T-RWD-009 — Integration:** HTTP con réplica y carreras clave/estado/límite/ACK; depende de 006 (AC-RWD-02/03).
- [x] **T-RWD-010 — Trazabilidad:** ejemplos sintéticos y mapeo a espera en Android; documentar recibos y purge 014 (AC-RWD-02/03).
- [x] **T-RWD-011 — Gate local/CI:** diff e inventario de 21 rutas intactas + 1; restore locked, build y pruebas autorizadas; registrar evidencia sin afirmar despliegue. Depende de 007–010.

## Matriz de evidencia

`U` = `OrderRewardTests`; `S` = pruebas de `OrderRewardSecurityTests.cs`; `I` = `OrderRewardIntegrationTests`. `—` indica que esa capa no es la fuente de evidencia. Los nombres abreviados identifican casos de esas suites. Las referencias de plan y tareas corresponden a este directorio.

| Requisito (spec → plan → T-RWD) | Implementación | Unit | Security | Integration | Estado local |
|---|---|---|---|---|---|
| Ruta, DI, `200 OrderDetail` (RWD-02 → §1 → 001/006) | `OrderRewardContract`, `OrderRewardController`, composición Orders | `Service_maps` / proyección | `Reward_Bearer_policy` | `Real_reward_receipt` | PASS |
| Solo dueño con cuenta activa (RWD-01/03 → §1–2 → 004) | Controller + `OrderService`, `OrderRewardService`, filtro dueño en Mongo | `Service_maps` / ajeno y ausente | `Reward_receipt` / ajeno y deshabilitado | `Real_reward_receipt` / ajeno | PASS |
| Clave única UUID D no cero (RWD-02 → §1 → 001/002) | `OrderRewardInput`, `OrderInput.TryId` | `Parser_checks` | `Reward_input` | Smoke Bloque 2 | PASS |
| Parser cerrado y 4 KiB (RWD-02 → §1 → 002) | `OrderRewardInput.ReadAsync` | `Parser_rejects`, `Parser_checks` | `Reward_input` | Smoke Bloque 2 | PASS |
| Decimal string positivo, ≤2 decimales (RWD-02 → §1–2 → 002/005) | `OrderInput.TryAmount`, `OrderRewardInput`, cálculo `decimal` en store | `Parser_preserves`, `Parser_rejects` | `Reward_input` / tipo inválido | `Real_reward_receipt`; smoke de negativos | PASS |
| Solo `Publicado` sin asignado (RWD-01/03 → §2 → 003/005) | Predicado y CAS en `MongoOrderRewardStore` | `Service_maps` / conflicto | — | `State_or_assignment` | PASS |
| Tope de `99999.99` (RWD-02 → §2 → 003/005) | `OrderRewardContract.MaxTotal`, cálculo en store | `Service_maps` / límite | — | `Limit_conflict`, `Concurrent_HTTP` / cap | PASS |
| Replay y conflicto de clave (RWD-04 → §2 → 003/005) | Recibo Mongo; comparación de delta en `OrderRewardService` | `Service_maps` / replay y conflicto | `Reward_receipt` / sin bypass | `Real_reward_receipt`, `Concurrent_HTTP` / same, `Transition_preserves` | PASS |
| Incrementos concurrentes (RWD-03 → §2 → 003/009) | CAS por importe y recibo atómico | — | — | `Concurrent_HTTP` / distinct, same, cap | PASS |
| Increase vs Accept (RWD-03 → §2 → 003/009) | CAS estado/asignado; transición de `MongoOrderStore` | — | — | `Concurrent_HTTP` y `Transition_preserves` / accept | PASS |
| Increase vs Cancel (RWD-03 → §2 → 003/009) | CAS estado; cancelación de `MongoOrderStore` | — | — | `Concurrent_HTTP` y `Transition_preserves` / cancel | PASS |
| CommitUnknown (RWD-04 → §2 → 005/009) | Una lectura en primario con mayoría; no se reemite escritura | `Service_maps` / ACK incierto | — | `Uncertain_ACK` / ambos resultados; simulación en el puerto | PASS |
| ProblemDetails, no-store y ocultación 404 (RWD-04 → §1–2 → 004/006/008) | Controller, `ApiProblemDetails`, `RequestContextMiddleware`, filtro dueño | `Service_maps` / missing | `Reward_input`, `Reward_receipt`, `Reward_Bearer_policy` | `Real_reward_receipt`; smoke Bloque 2 | PASS |
| BSON compatible (AC-RWD-03 → §1–3 → 003/009) | `OrderDocument` intacto; sólo `amount`/`updatedAt` cambian en Orders | `OrderBsonCompatibilityTests` | — | `Real_reward_receipt`; compatibilidad de réplica Delivery | PASS |
| Create sin regresión (AC-RWD-03 → §1–3 → 002/009) | Gramática de Create intacta; clave y fingerprint separados del recibo | `OrderContractTests` | `Order_media…` | `Real_reward_receipt`; `OrdersIntegrationTests` | PASS |
| Delivery sin regresión (AC-RWD-03 → §1–3 → 006/009) | Sin cambios al controlador ni transiciones Delivery | `OrderDeliveryTests` | Bearer Delivery | `DeliveryIntegrationTests`, ambas carreras 013 | PASS |
| Media y telemetría (RWD-04 → §1/3 → 006/008) | `OrderMediaService.SignVisibleAsync` y proyección compartida; logs del controller/servicio con resultado y latencia sin datos del pedido | `Service_maps` / proyección | `Order_media…` (firmado y fallback compartidos), `Reward_receipt` / log seguro | `OrdersIntegrationTests` / Media | PASS por revisión y regresión compartida; sin ejercicio dedicado de Media adjunta en 013 |

## Ejemplo sintético y custodia de recibos

En `EsperaPublicacionScreen`, confirmar sobre el ID devuelto por Backend (no uno de demo). Ejemplo de intención: `POST /api/v1/orders/11111111-1111-4111-8111-111111111111/increase-reward`, Bearer normal, `Content-Type: application/json`, `Idempotency-Key: 22222222-2222-4222-8222-222222222222`, cuerpo `{"incremento":"10.00"}`. Con un importe anterior `20.00`, el `200` trae el `OrderDetail` vigente con el mismo `id` y `cost: "30.00"`. Actualizar la UI con ese detalle, no con el total local. Ante respuesta perdida o `503`, conservar la misma clave y delta; ante `409`, releer. El ejemplo no modifica Android.

El recibo `orderRewardUpdates` usa `_id: {orderId,key}`, `delta` Decimal128 y `createdAt` UTC; el índice secundario de búsqueda por pedido usa `_id.orderId`. El recibo no guarda payload, actor ni respuesta y no lleva TTL independiente. El [purge futuro de Spec 014](../014-account-deletion/spec.md#3-política-de-datos--delacc-03) debe eliminar los recibos del titular borrado o del pedido purgado según su política, sin borrar operaciones ajenas. No se ejecutó ninguna purga.

## Gate de cierre local

- Restore `--locked-mode` con NuGet público y build Release con SDK `10.0.300`: PASS, 0 errores y 0 advertencias. La caché inicial no tenía todos los packs de runtime requeridos por ese SDK. Build con `10.0.403`: BLOCKED por SDK ausente, sin modificar `global.json`.
- Pruebas: 68/68 unit, 78/78 security, 26/26 integration con Docker local; 172/172 total. De ellas, 73 formales de 013: 40/16/17. `Concurrent_cancellation_has_exactly_one_confirmed_mutation`: PASS.
- Inventario: 21 rutas V1 anteriores intactas, 1 nueva, 22 actuales. `git diff --check`: PASS. CI por inspección: los paths activan build, pruebas, SAST, SCA y gates de contenedor; el listado fijo del control de contratos no exige 013 por nombre, pero la suite de integración completa sí ejecuta sus casos. No se ejecutó CI remoto ni se acredita despliegue.
