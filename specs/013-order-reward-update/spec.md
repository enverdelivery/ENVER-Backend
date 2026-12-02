# Especificación 013 — Aumento de recompensa del pedido

**v0.1.0 · Borrador para revisión · Solo diseño.** Rige la [constitución](../../.specify/memory/constitution.md). No autoriza ejecución técnica.

## 1. Propósito, alcance y fuentes

- **Observado:** Android `EsperaPublicacionScreen.kt:49–95` muestra la acción mientras espera aceptación y pide un incremento; `PedidoSolicitanteModels.kt` (`LogicaRecompensa`, FT-10 R5) y `TransicionesPedidoTest.kt` ejercen tope `99999.99`. El callback entrega un total calculado localmente; el repositorio real no lo publica. FT-10 independiente no estuvo disponible. FT-03/04 en el HEAD móvil son flujo local; FT-07 no define esta mutación.
- **Confirmado:** aumentar `tarifa` (importe MXN existente), no editar pedido en general. Sin wallet, comisión, precio de producto, saldo, transferencia ni cambio de estado. [006](../006-orders/spec.md) y [007](../007-delivery/spec.md) gobiernan el agregado; Create y Cancel no cubren este flujo.
- **Propuesta RWD-01:** acción sólo del solicitante dueño, con cuenta activa y pedido `Publicado` sin asignado. No después de Accept, ni en terminales. No copiar `Double`, total ni botón `+$10` como regla de servidor.

## 2. Contrato HTTP y validación — RWD-02

| Método y ruta | Solicitud | Éxito |
|---|---|---|
| `POST /api/v1/orders/{id}/increase-reward` | `Authorization: Bearer …`, exactamente un `Idempotency-Key` (UUID no vacío, formato D como Create); JSON `{"incremento":"10.00"}` | `200` con `OrderDetail` actual, mismo `id`, `cost` string de dos decimales, `updatedAt` UTC; aplicación nueva y replay confirmado usan `200`, sin `Location` |

`POST` es una acción relativa, como las transiciones bajo Orders, no reemplazo `PUT` ni PATCH general. UUID de ruta conforme a `OrderInput.TryId`; sin query. Sólo objeto UTF-8 `application/json` de hasta 4 KiB, charset ausente o UTF-8, sin codificación salvo identity, profundidad máxima 4; rechazar extra, duplicados, casing distinto, `null`, cuerpo vacío, total/floats/actor. `incremento` sigue la gramática exacta de `OrderInput`: dígitos ASCII, punto opcional con 1–2 decimales, sin signo, espacios, exponente, coma ni redondeo; ceros iniciales permitidos y escala normalizada para replay. Exigir `> 0`; ningún cálculo monetario en float binario. El nuevo total no puede exceder **99999.99 MXN** en esta operación, derivado del formulario móvil. Un pedido histórico con importe superior sigue legible e inalterado, pero no admite el aumento. No imponer este tope en Create.

## 3. Autorización, persistencia y concurrencia — RWD-03

Bearer normal y cuenta activa; identidad de `sub`, nunca del cuerpo/rol. Buscar por dueño, aunque el feed sea visible; pedido ajeno y ausente son indistinguibles. Actualizar **sólo** `orders.amount` Decimal128 y `updatedAt` (UTC monotónico, sin retroceder frente al snapshot previo). No modificar `fingerprint` original, `idempotencyKey`, `delivery`, `status`, índices existentes ni BSON de `orders`. Guardar recibo separado por pedido y clave con delta canónico, sin payload, PII ni snapshot de respuesta. Insertar recibo y actualizar Order en **una transacción Mongo**; filtro CAS por ID, dueño, estado, asignado nulo e importe observado. Dos claves válidas concurrentes acumulan ambos incrementos si ambos caben y el estado sigue elegible; ante tope sólo se admiten los que quepan. Accept/Cancel compiten sobre el mismo documento: aumento anterior a la transición queda incluido; transición anterior corta el aumento.

## 4. Reenvío y errores — RWD-04

La misma clave para el mismo pedido se genera por confirmación de UI y se conserva en retries (no se comparte espacio con Create ni entre pedidos). Misma clave y delta equivalente: `200` con detalle vigente, incluso si el pedido avanzó, siempre que actor siga autorizado; nunca reescribe ni vuelve a calcular. Misma clave y delta diferente: `409 idempotency_conflict`. Se consulta recibo antes de evaluar estado para una mutación nueva. Recibo nunca expira independientemente mientras sobreviva el pedido/asociación de dueño; [014](../014-account-deletion/spec.md) lo purga cuando corresponda. No se guardan intentos rechazados. ACK incierto: reconciliar con recibo/orden leídos en primario con mayoría, bajo presupuesto; si no se confirma resulta `503`, no repetir con otra clave ni asumir que no se aplicó.

| HTTP | `code` / condición |
|---|---|
| `400` / `413` / `415` | `validation_failed`, `payload_too_large`, `unsupported_media_type`; incluye UUID/clave/formato inválidos |
| `401` / `403` | Bearer ausente/inválido/revocado / cuenta no activa |
| `404` | `not_found`, inexistente o no propio |
| `409` | `idempotency_conflict`; `order_state_conflict` nuevo en estado incompatible; `reward_limit_exceeded` si el total superaría el tope, sólo para dueño |
| `503` | `temporarily_unavailable`, presupuesto/autoridad/commit incierto |

Usar `ProblemDetails` con `code`, `traceId`, campos estáticos si aplican y `Cache-Control: no-store`. Registrar operación, resultado, latencia y conflictos/indeterminación, sin actor, clave, importes, cuerpos ni URLs firmadas. La firma de Media no es una segunda escritura: reutilizar mapping y fallback existente a `imageUrl:null` cuando no se firma.

## 5. Aceptación, compatibilidad e impacto móvil

- **AC-RWD-01:** contrato estricto y matriz owner/no-owner × estados; `Publicado` sin asignado es el único caso de nueva mutación. Sin disminución, overflow ni desajuste de escala; `99999.99` se admite como total.
- **AC-RWD-02:** en dos clientes reales de prueba, claves distintas suman; misma clave sólo suma una vez; payload diferente, carreras con límite/Cancel/Accept y pérdida de ACK producen los resultados definidos.
- **AC-RWD-03:** mismo formato de Order/BSON y 21 rutas existentes intactas; replay de Create devuelve el detalle vigente sin volver al importe original ni cambiar el fingerprint.
- **Riesgo:** aplicar delta dos veces causa un importe incorrecto; sólo un recibo unido al commit hace seguro el retry. Mongo local debe acreditar topología de réplica, permisos e índices antes de calificar persistencia; no hay bypass sin transacciones.
- **Móvil futuro:** usar ID real y delta decimal exacto, no total de demo; actualizar pantalla sólo desde `200`, retener clave y delta hasta reconciliar, y volver a consultar el pedido ante `409`. No se edita Android aquí.
