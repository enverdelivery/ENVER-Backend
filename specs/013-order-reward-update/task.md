# Tareas 013 — Aumento de recompensa del pedido

**Borrador · PENDIENTE / NO EJECUTADA.** [Spec](spec.md) · [Plan](plan.md). Orden inicial; la aprobación documental no ejecuta tareas.

- [ ] **T-RWD-001 — Contrato:** formalizar ruta, `incremento`, header, `200` y mapping de conflictos (AC-RWD-01).
- [ ] **T-RWD-002 — Parser:** cubrir gramática compartida, topes de request y normalización del delta sin cambiar Create; depende de 001 (AC-RWD-01/03).
- [ ] **T-RWD-003 — Persistencia:** nuevo recibo Mongo/índice, sesión, CAS y transacción; depende de 001 (AC-RWD-02/03).
- [ ] **T-RWD-004 — Autorización:** cuenta activa y lectura estrictamente por dueño, precedencia `404`; depende de 001 (AC-RWD-01).
- [ ] **T-RWD-005 — Servicio:** cálculo, replay previa autorización, reconciliación acotada; depende de 002–004 (AC-RWD-01/02).
- [ ] **T-RWD-006 — HTTP/DI:** controller y composición sin cambiar rutas previas; depende de 005 (AC-RWD-01/03).
- [ ] **T-RWD-007 — Unit:** validar importes, estados, límites y resultados de replay (AC-RWD-01/02).
- [ ] **T-RWD-008 — Security:** Bearer, ownership/ocultación, entradas malformadas y no exposición (AC-RWD-01).
- [ ] **T-RWD-009 — Integration:** HTTP con réplica y carreras clave/estado/límite/ACK; depende de 006 (AC-RWD-02/03).
- [ ] **T-RWD-010 — Trazabilidad:** ejemplos sintéticos y mapeo a espera en Android; documentar recibos y purge 014 (AC-RWD-02/03).
- [ ] **T-RWD-011 — Gate local/CI:** diff e inventario de 21 rutas intactas + 1; restore locked, build y pruebas autorizadas; registrar evidencia sin afirmar despliegue. Depende de 007–010.
