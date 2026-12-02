# Plan 013 — Aumento de recompensa del pedido

**v0.1.0 · Borrador para revisión.** [Spec](spec.md) · [Tareas](task.md). Sólo arquitectura propuesta; **primer módulo** a implementar con autorización aparte.

## 1. Reutilización y diseño

Nuevo controlador de acción bajo Orders para no tocar el despacho de las 11 rutas existentes. Usa política Normal, `ValidatedJwtIdentity`, cuenta activa de `OrderService`, `RequestBudget`, `ApiProblemDetails`, `OrderDetail`, firma existente y `TimeProvider`. Extraer/reutilizar **sin cambiar la semántica** de `OrderInput.TryAmount`; no generalizar el parser HTTP ni la infraestructura de todas las features. Componer un puerto de mutación estrecho sobre Mongo existente.

| Archivo futuro (bajo `Enver.API/`) | Cambio | Razón | Riesgo / control |
|---|---|---|---|
| `Controllers/OrderRewardController.cs` (crear) | Único POST, parser acotado y mapping | Mantener rutas anteriores aisladas | Duplicidad de rutas; inventario antes/después |
| `Features/Orders/Contracts/OrderRewardInput.cs` (crear), `Features/Orders/Contracts/OrderInput.cs` (modificar) | DTO cerrado; exponer helper monetario actual al módulo | Una gramática sin divergencia | Caracterizar positivos/negativos de Create antes del cambio |
| `Features/Orders/Application/OrderRewardService.cs`, `Features/Orders/Application/IOrderRewardStore.cs` (crear) | Reglas, outcomes, reenvío y puerto transaccional | Sin órdenes paralelas ni cambios al `IOrderStore` público actual | No convertir lectura de replay en permiso |
| `Infrastructure/MongoDB/MongoOrderRewardStore.cs` (crear) | Reutilizar `OrderDocument`; `orderRewardUpdates` con `_id` compuesto `{orderId,key}`, delta Decimal128 y UTC; índice secundario `{orderId:1}` para purge por pedido | Unicidad, confirmación y limpieza acotadas | Transacción, tamaño y permisos de colección; no añadir fields a `OrderDocument` |
| `Composition/OrdersServiceCollectionExtensions.cs` (modificar) | Registrar puerto y servicio | Reutilizar cliente/DB existentes | No modificar opciones o arranque ajenos |

## 2. Escritura y reconciliación (PLD-RWD-01)

Preparar colección/índice fuera de la transacción; patrón de sesión/majority de `MongoRescuerEligibilityStore`. Leer owner/recibo y calcular en decimal con `checked` y comprobación exacta de escala (mientras importe y delta puedan caber bajo el tope, no hay redondeo). Si el delta por sí solo supera el tope devuelve `reward_limit_exceeded` sólo después de verificar propiedad y estado. Actualizar importe por `$set` condicional y agregar recibo en la misma transacción. Conflicto transitorio: reintentar **transacción abortada confirmada** con misma clave y snapshot fresco dentro del presupuesto; ante commit desconocido no lanzar otro delta, sólo confirmar commit o leer el recibo. Leer `OrderDetail` vigente con las reglas de proyección actuales; no guardar respuesta o URL. No añadir TTL que reabra una clave; medir volumen por pedido antes de abrir tráfico, sin imponer cuotas nuevas a las 21 rutas.

## 3. Pruebas propuestas y entrega a móvil

| Capa | Pruebas / archivo propuesto |
|---|---|
| Unit | `tests/Enver.API.UnitTests/OrderRewardTests.cs`: grammar, escala, cap, overflow/importe legado, matriz estados, replay normalizado, perdido/contradictorio; `OrderContractTests.cs` caracteriza Create sin cambio. |
| Security | `tests/Enver.API.SecurityTests/OrderRewardSecurityTests.cs`: harness de `OrderAuthenticationTests`, `401`/revocación no disponible, UUID/clave inválida o repetida, JSON/duplicados/extras/query/cuerpo excesivo y media type, orden ajena `404` sin filtración; verificar telemetría. |
| Integration | `tests/Enver.API.IntegrationTests/OrderRewardIntegrationTests.cs`: HTTP → pipeline Auth → controller → servicio → Mongo replica fixture de 010; dos clientes independientes y barreras deterministas; replays, cambio de payload, tope, Cancel/Accept, ACK perdido; 006/007 y BSON anterior. |

Publicar ejemplos sintéticos para `EsperaPublicacionScreen` (delta/key/response; mantener la clave frente a error de red). Implementación MVP sin fotos requeridas ni dependencia de 011/012/014. Verificación posterior con .NET pinado `10.0.403`, restore locked y gates CI existentes sin editar workflows. Sin cambios cloud.
