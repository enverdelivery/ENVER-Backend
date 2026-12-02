# Tareas 014 — Eliminación de cuenta y purga de datos personales

**Borrador · PENDIENTE / NO EJECUTADA.** [Spec](spec.md) · [Plan](plan.md). Requiere aprobación de política e implementación separada; no abre enlazado móvil ni acceso DEV.

- [ ] **T-DELACC-001 — Política/contrato:** ratificar bloqueo de entregas activas, alcance de redacción/retención, DELETE bodyless, `iat`, `202` y reenvío (AC-DELACC-01/02).
- [ ] **T-DELACC-002 — Persistencia:** documentar DDL de job, media-work, fence y TTL post-finalización, consultas/lotes; depende de 001 (AC-DELACC-02/03).
- [ ] **T-DELACC-003 — Autorización de cierre:** policy exacta, rechazo global de sesiones y fallos fail-closed sin modificar JWT/Logout para sanos (AC-DELACC-01/04).
- [ ] **T-DELACC-004 — Guardas de mutaciones de cuenta:** registro secundario, rehash, perfil, elegibilidad y datos de pago acoplados al fence; depende de 002/003 (AC-DELACC-01/03).
- [ ] **T-DELACC-005 — Guardas de mutaciones compartidas:** Orders/Delivery/Rating/Reports/Reward y su visibilidad; serializar Accept y adjuntos por actores afectados; depende de 002/003 (AC-DELACC-03/04).
- [ ] **T-DELACC-006 — Entrada y HTTP:** DELETE, parser cero bytes, recencia y reconciliación de aceptación; no empezar tareas si una ejecución compatible no puede completarlas; depende de 002–005 (AC-DELACC-01).
- [ ] **T-DELACC-007 — Worker:** lease con revisión, lotes, checkpoints, retomado/backoff y telemetría; depende de 002 (AC-DELACC-03).
- [ ] **T-DELACC-008 — Mongo privado:** eliminación idempotente de exclusivos, cuotas y credenciales; depende de 004/007 (AC-DELACC-02).
- [ ] **T-DELACC-009 — Mongo compartido:** sustituir IDs, redactar payload y preservar relaciones sin cambio BSON, controlar índices; depende de 005/007 (AC-DELACC-02/04).
- [ ] **T-DELACC-010 — Purge Media:** intenciones/drenaje, adapter S3 acotado con fixture, desvinculación y confirmación por versión/clave; depende de 005/007/009 (AC-DELACC-02/03).
- [ ] **T-DELACC-011 — Cierre:** verificaciones de ausencia, TTL de estado seguridad, transición tombstone y DI del worker; depende de 008–010 (AC-DELACC-01–03).
- [ ] **T-DELACC-012 — Unit:** clasificación, reemplazo sin colisión, reglas de invalidación, lease y replay (AC-DELACC-01–03).
- [ ] **T-DELACC-013 — Security:** `401/403`, spoofing, parser/bytes/UUID, todos los JWT, aislamiento y sin logs/PII (AC-DELACC-01/04).
- [ ] **T-DELACC-014 — Integration:** dos réplicas locales, fallos por etapa/ACK, reinicio, carreras, S3 sintético y lecturas BSON compartidas; depende de 011 (AC-DELACC-01–04).
- [ ] **T-DELACC-015 — Trazabilidad:** contrato móvil de `202`/error, runbook no sensible de jobs pendientes, matriz de retención/restore autorizada y evidencia por gate (AC-DELACC-02–04).
- [ ] **T-DELACC-016 — Verificación/gate:** build/tests/CI local autorizado y regresión de 21 rutas; antes de habilitar algún entorno, confirmar permisos/topología/retención, barrera S3 y prohibición de escritores legacy; depende de 012–015. No despliega por sí sola.
