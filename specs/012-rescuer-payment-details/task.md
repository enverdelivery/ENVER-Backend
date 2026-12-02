# Tareas 012 — Datos de pago del Rescatista

**Borrador · PENDIENTE / NO EJECUTADA.** [Spec](spec.md) · [Plan](plan.md).

- [ ] **T-PAY-001 — Contrato:** cerrar cuatro rutas, DTO masked/full y representación de ausencia (AC-PAY-01/02).
- [ ] **T-PAY-002 — Validación:** parser limitado y normalización/checksum estrictos; depende de 001 (AC-PAY-01).
- [ ] **T-PAY-003 — Protección:** adaptador AES-GCM con key version y fixture sintético; depende de 001 (AC-PAY-03).
- [ ] **T-PAY-004 — Persistencia:** colección por UUID, upsert/delete y confirmación; depende de 003 (AC-PAY-01/03).
- [ ] **T-PAY-005 — Autorización:** CRUD por `sub`; consulta por dueño/estado/asignado activo sin IDOR (AC-PAY-02).
- [ ] **T-PAY-006 — Servicio:** read/write, máscaras, no-store y errores sanitized; depende de 002, 004, 005 (AC-PAY-01–03).
- [ ] **T-PAY-007 — Controller/DI:** cablear cuatro rutas sin reemplazar controladores actuales; depende de 006 (AC-PAY-01/02).
- [ ] **T-PAY-008 — Unit:** campos, checksum, ámbito, fallos criptográficos y replay (AC-PAY-01–03).
- [ ] **T-PAY-009 — Security:** Bearer, ownership, JSON/bytes y privacidad, actores y estados negativos (AC-PAY-02/03).
- [ ] **T-PAY-010 — Integration:** fixtures HTTP/Mongo, concurrentes, mapping y perfil legado; depende de 007 (AC-PAY-01–03).
- [ ] **T-PAY-011 — Trazabilidad:** ejemplos no sensibles, integración futura Android y purge por UUID (AC-PAY-01–03).
- [ ] **T-PAY-012 — Gate:** verificar restore/build/suites locales y CI sin cambios de workflows, diff e inventario; requiere 008–011. No habilitar entorno con HTTPS de origen o custodia de llave no acreditados.
