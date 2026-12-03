# Especificación 012 — Datos de pago del Rescatista

**v0.1.1 · Alcance autorizado para implementación local con datos y claves sintéticos.** Sin autorización operativa. [Constitución](../../.specify/memory/constitution.md).

## 1. Propósito y fuentes

- **Observado:** `RescuerFlowHost.kt`/`RescuerBankScreen.kt` (FT-08) ofrecen datos bancarios opcionales durante el flujo local. `ValidacionBancaria.kt` admite 10/16/18 dígitos y sólo aplica verificador a 18. `PerfilScreen.kt:867–909` muestra titular y últimos cuatro; `SeguimientoScreen.kt:52` abre `PagoScreen.kt`, que permite ver/copiar la CLABE para un pago **fuera de ENVER**. Android guarda datos cifrados localmente (también `SecurityAlmacenamientoTest`, FT-09); FT-08/09/10 independientes no estuvieron disponibles. FT-05 original no define contrato bancario.
- **Confirmado:** administrar datos mínimos para pago externo, separados de 005/010. No efectuar transferencias, SPEI, cobros, saldo, retiros, wallet ni verificación de cuenta/titular. No almacenar tarjetas (PAN), cuenta de 10 dígitos, CVV, NIP, contraseña, banco ni dato adicional. La UI demo de tarjeta/cuenta no amplía el alcance.
- **PAY-01 confirmado para el incremento local:** persistir sólo `titular` y **CLABE**. Una cuenta activa puede administrar sus datos antes de incorporarse o después de perder elegibilidad. Esta acción no habilita ni reemplaza enrollment, `activeRole`, eligibility ni accept. No hay información pública por ID de Rescatista.

## 2. Endpoints, actores y estados — PAY-02

| Método y ruta | Solicitud | Éxito |
|---|---|---|
| `GET /api/v1/users/me/rescuer-payment-details` | Bearer normal, sin cuerpo ni query | `200 {"titular":"Nombre Ejemplo","clabeLast4":"0000"}`; no documento: `404` |
| `PUT /api/v1/users/me/rescuer-payment-details` | Bearer normal; JSON exactamente `{ titular: string, clabe: string }` | `200` mismo DTO enmascarado; crea o reemplaza par completo |
| `DELETE /api/v1/users/me/rescuer-payment-details` | Bearer normal, sin cuerpo ni query | `204` sin cuerpo; también si ya no hay documento |
| `GET /api/v1/orders/{id}/rescuer-payment-details` | Bearer normal y UUID formato D no vacío, sin cuerpo ni query | `200` con exactamente `titular` y `clabe` (strings) |

Las tres primeras rutas sólo aplican a `sub` activo. La cuarta sólo permite al **dueño activo** del pedido ver el par vigente del `rescuerId` **efectivamente asignado y con cuenta activa**, en `Aceptado`, `En camino`, `Llegué` o `Esperando confirmación` (pantalla Seguimiento). No `Publicado`, `Cancelado` o `Completado`; no listado histórico de cuentas ni lookup por ID de rescatista. Jamás autorizar por `activeRole` ni exigir elegibilidad actual de 010 para una entrega ya asignada. Un tercero, el propio asignado usando la ruta de Order, la falta de asignación, estado no autorizado, cuenta receptora inactiva o documento ausente devuelven el mismo `404`. No guardar snapshots bancarios en Orders.

## 3. Validación, persistencia y concurrencia — PAY-03

- PUT: UTF-8 JSON, máximo 4 KiB, `application/json` (charset ausente/UTF-8; sin compresión), profundidad 4. Rechazar campo extra, casing, duplicado, `null`, número, parcial, ruta/query de usuario o cuerpo en otras acciones.
- `titular`: NFC, recorte de espacios ASCII de borde y colapso de espacios ASCII internos; 1–40 escalares, letras Unicode y marcas combinantes unidas a una letra, separadas por espacios. Rechazar control, bidi de formato y entrada no válida, sin truncar. No comparar contra el nombre de perfil ni acreditar titularidad bancaria.
- `clabe`: **exactamente 18 dígitos ASCII**; validación estricta en servidor sin recortar, filtrar ni agregar ceros. Se conserva como string y se valida Mod 10 (pesos 3,7,1 sobre primeros 17; último = `(10 - suma % 10) % 10`). No equivale a una cuenta real.
- Un documento privado por UUID, separado de `users`, `userProfiles`, Orders y elegibilidad; cifrado autenticado reversible de ambos valores con llave dedicada y versionada, adicional al cifrado del store, nonce por escritura y autenticación del contexto de usuario/versión. No indexar ni persistir CLABE en claro o últimos cuatro. DTOs de wire y persistencia separados.
- PUT es reemplazo absoluto atómico, no patch; misma representación es idempotente para el estado, sin necesidad de `Idempotency-Key`. Dos PUT o PUT/DELETE se ordenan por la escritura confirmada (última gana), nunca resultan pares mezclados. El cliente no reintenta un PUT antiguo automáticamente tras editar/borrar: releer estado y confirmar reemplazo. DELETE sólo `204` tras ausencia/borrado confirmado; cualquier incertidumbre no reconciliable es `503`. 014 bloqueará escrituras concurrentes con purge antes de habilitarlo.

- Ante escritura incierta, una lectura acotada del estado vigente puede confirmar el par normalizado pedido (PUT) o la ausencia (DELETE), no la autoría de la última mutación. Una mutación posterior puede cambiar ese estado; no se promete ausencia permanente. Sin evidencia suficiente, `503`, sin repetir la escritura.

## 4. Seguridad, errores y éxito — PAY-04

`ProblemDetails` sanitizado con `code` y `traceId`, sin echo; `400 validation_failed`, `413 payload_too_large`, `415 unsupported_media_type`, `401` token inválido/revocado, `403` cuenta solicitante inactiva, `404 not_found` según §2, `503 temporarily_unavailable` para revocación, DB, estado o llave inciertos. Bearer y cuenta antes de leer/devolver PII. Para lectura de Order iniciar en pedido propio, no en tabla bancaria; comprobar autorización/estado en snapshot coherente y revalidar si falta certeza antes de divulgar. `Cache-Control: no-store` para las cuatro rutas. No loguear cuerpo, resultado bancario, últimos cuatro, proveedor de cifrado ni IDs; sólo operación/outcome/latencia/traceId. Nunca cifrar con llave JWT o de cuotas/cursor. Sin TLS protegido en todos los saltos que lleven datos bancarios **no habilitar flujo real**; HTTPS al viewer por sí solo no basta.

Para el incremento local, el punto de autorización de Order es el snapshot Mongo único: solicitante activo, pedido propio, estado/asignación, receptor activo y registro vigente. Un cambio ya visible en ese snapshot impide divulgar si rompe las precondiciones; una mutación posterior que se solapa con una lectura autorizada no invalida retrospectivamente la respuesta. Confirmar la lectura dentro del presupuesto o fallar con `503`, sin fallback a lecturas independientes. JWT y revocación siguen en `Authentication.Normal`, fuera de la transacción; no se promete atomicidad con esos controles. Esta semántica queda pendiente de ratificación operativa. El host normal no registra material criptográfico para 012 y falla cerrado.

## 5. Criterios, compatibilidad e impacto móvil

- **AC-PAY-01:** cuatro rutas, round trip con CLABE sintética y ceros, checksum estricto, CRUD propio y respuestas enmascaradas; nadie obtiene datos mediante otro UUID.
- **AC-PAY-02:** matriz dueño/tercero/asignado × estados y documento/cuenta del rescuer; solo se entrega el par requerido a dueño autorizado, sin datos en caché/logs ni diagnóstico.
- **AC-PAY-03:** ciphertext y versión recuperables con material sintético autorizado en pruebas; fallo de llave `503`, sin fallback ni exposición; PUT/DELETE concurrentes son atómicos. El borrado bancario propio se acredita localmente; 014 deberá eliminar por UUID sin descifrar, cercar la recreación y ocultar datos del sujeto cercado. No se acredita purge integral.
- **Compatibilidad:** 21 contratos históricos más las tres rutas de 011 en la base local; ninguno cambia, ni sus documentos BSON. `GET /users/me` no gana campos. Android futuro: formulario CLABE-only con estado vacío honesto, reemplazo de ambos campos, opción mínima de retirada dentro de datos bancarios (no retiro de saldo), y mostrar/copy sensible sólo en orden permitido. No subir datos demo/locales automáticamente.
- **Riesgos:** exposición de PII financiera, pérdida de llave y visibilidad de datos obsoletos. Pruebas locales con material sintético; producción/DEV operativo requieren custodia de llave separada y canal cifrado acreditados.
