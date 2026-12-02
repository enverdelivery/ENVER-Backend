# Tareas 011 — Reportes e historial de mediación

**Borrador · PENDIENTE / NO EJECUTADA.** [Spec](spec.md) · [Plan](plan.md).

- [ ] **T-RPT-001 — Contratos:** fijar tres rutas, categorías, detalle mínimo y ausencia de workflow (AC-RPT-01/02).
- [ ] **T-RPT-002 — Parser:** UUID, UTF-8, tamaño, campos/categorías, página y cursor de dominio separado; depende de 001 (AC-RPT-01/02).
- [ ] **T-RPT-003 — Store:** BSON nuevo, DDL/índices, relaciones, lectura/keyset; depende de 001 (AC-RPT-02/03).
- [ ] **T-RPT-004 — Autorización:** actor activo/owner, estados de creación y sólo autor en lecturas (AC-RPT-01/02).
- [ ] **T-RPT-005 — Media:** factorizar preparación sin cambiar 008/006, vincular marca y firmar sólo después de permiso (AC-RPT-03).
- [ ] **T-RPT-006 — Servicio:** reconciliación y replay normalizado, expiración/ACK incierto; depende de 002–005 (AC-RPT-01/03).
- [ ] **T-RPT-007 — Controller/DI:** mapear las tres rutas y safe errors; depende de 006 (AC-RPT-01/02).
- [ ] **T-RPT-008 — Unit:** reglas, parser/cursor, visibilidad y negativos de replay (AC-RPT-01–03).
- [ ] **T-RPT-009 — Security:** ownership, MIME/media ajena, token, cursor/ID, JSON inválido/extras/límite y telemetría (AC-RPT-01–03).
- [ ] **T-RPT-010 — Integration:** HTTP/Mongo, evidencia con adapter fake, carreras y ACK; depende de 007 (AC-RPT-02/03).
- [ ] **T-RPT-011 — Trazabilidad:** preparar ejemplos y mapping móvil, documentar retención/tratamiento 014 (AC-RPT-01–03).
- [ ] **T-RPT-012 — Gate:** restore/build/suites/regresiones, diff de rutas y evidencia; depende de 008–011. No llamar AWS ni tocar releases legacy.
