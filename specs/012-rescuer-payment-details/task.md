# Tareas 012 — Datos de pago del Rescatista

**Incremento local, datos y claves exclusivamente sintéticos.** [Spec](spec.md) · [Plan](plan.md). PASS no autoriza activación ni acredita Android o purge 014.

- [x] **T-PAY-001 — PASS.** Cuatro rutas, DTO enmascarado/completo y ausencia probados por HTTP (AC-PAY-01/02).
- [x] **T-PAY-002 — PASS.** Parser acotado, Unicode/NFC, checksum, ceros y negativos en unitarias e integración (AC-PAY-01).
- [x] **T-PAY-003 — PASS local.** AES-GCM, nonce nuevo, tag y contexto usuario/versión; lectura con clave anterior sintética, rechazo de manipulación e intercambio (AC-PAY-03).
- [x] **T-PAY-004 — PASS.** BSON cerrado, índice `_id`, datos bancarios no persistidos en claro; reemplazo y borrado en Mongo real (AC-PAY-01/03).
- [x] **T-PAY-005 — PASS local.** Sujeto, cuenta activa, propiedad y asignación; lectura de pedido en snapshot verificada ante tres mutaciones; sin ratificación operativa (AC-PAY-02).
- [x] **T-PAY-006 — PASS.** Máscaras, errores, `no-store` y una relectura ante resultados inciertos. Incertidumbre inyectada después de ACK real, no pérdida de red (AC-PAY-01–03).
- [x] **T-PAY-007 — PASS.** Cuatro rutas con DI independiente de 010; en host normal ninguna operación habilitada ni colección creada (AC-PAY-01/02).
- [x] **T-PAY-008 — PASS.** 24/24 unitarias propias de validación y cifrado; replay funcional cubierto en integración (AC-PAY-01–03).
- [x] **T-PAY-009 — PASS.** 1/1 prueba de seguridad propia, más casos HTTP de aislamiento, estados, datos enmascarados, errores y logs en integración (AC-PAY-02/03).
- [x] **T-PAY-010 — PASS local.** 4/4 IT con Mongo real y Testcontainers. PUT/PUT y PUT/DELETE entre hosts y carreras de snapshot con cierre, baja del registro e inactivación. No acredita la cerca integral de 014 (AC-PAY-01–03).
- [x] **T-PAY-011 — PASS documental.** Ejemplo del contrato, limitación de Android y enlace a purge por UUID en spec/plan; sin ejecución de Android (AC-PAY-01–03).
- [ ] **T-PAY-012 — PARTIAL.** Restore locked y Release SDK 10.0.403 (0 errores/avisos); unitarias dirigidas 74/74, seguridad dirigida 6/6, IT propias 4/4 y regresión Mongo dirigida 10/10 (Perfil, Orders/Media, Delivery y Enrollment). Inventario 24 rutas previas sin cambios, 4 nuevas. CI remoto pendiente; sin habilitar entornos compartidos.
