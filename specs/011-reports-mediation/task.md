# Tareas 011 — Reportes e historial de mediación

**Evidencia del MVP local · 11 PASS, 1 PARTIAL.** [Spec](spec.md) · [Plan](plan.md). PASS se limita al alcance local; no implica publicación, validación Android ni activación de adjuntos.

- [x] **T-RPT-001 — PASS.** Tres rutas, categorías, proyección privada y ausencia de workflow; `Completado` queda pendiente para altas (AC-RPT-01/02).
- [x] **T-RPT-002 — PASS.** Parser estricto y cursor ligado a sujeto/ámbito; positivos, negativos y límites en `ReportTests` (AC-RPT-01/02).
- [x] **T-RPT-003 — PASS.** BSON, los tres índices y keyset con empate acreditados en MongoDB 7.0.48 de Testcontainers (AC-RPT-02/03).
- [x] **T-RPT-004 — PASS.** Bearer normal, cuenta activa, matriz de altas y lecturas sólo para autor, acreditados por HTTP (AC-RPT-01/02).
- [ ] **T-RPT-005 — PARTIAL.** Promoción, marca, carreras entre propósitos y firma privada verificadas con almacenamiento simulado; SDK local conserva la condición de copia de 008. Exclusión remota no acreditada, adaptador no registrado en el host normal (AC-RPT-03).
- [x] **T-RPT-006 — PASS.** Replay y relectura acotada; resultado incierto tras insert real inyectado en el puerto, sin atribuir una pérdida de ACK a la red (AC-RPT-01/03).
- [x] **T-RPT-007 — PASS.** Tres rutas nuevas en módulo propio, `no-store` y Problem Details; precedencia de Auth acreditada (AC-RPT-01/02).
- [x] **T-RPT-008 — PASS.** 24 unitarias propias: categorías, parser, cursor, marcas y exclusividad local (AC-RPT-01–03).
- [x] **T-RPT-009 — PASS.** Prueba de seguridad propia y controles por HTTP en integración: revocación, permisos, entrada y ausencia de datos sensibles en contratos y logs (AC-RPT-01–03).
- [x] **T-RPT-010 — PASS.** 3/3 IT propias: HTTP/Mongo, dos hosts, pérdida de resultado inyectada, ganador idéntico/diferente/sanitizado, ausencia e incertidumbre, fallo de evidencia, cierre entre lecturas y evidencia con adaptador simulado (AC-RPT-02/03).
- [x] **T-RPT-011 — PASS.** Ejemplos y mapping móvil en spec/plan; huérfanos y redacción enlazados a 014. No se ejecutó Android ni se implementó purge (AC-RPT-01–03).
- [x] **T-RPT-012 — PASS.** Release .NET 10.0.403 y restore locked; 64/64 unitarias, 8/8 seguridad, 9/9 integración en la confirmación, sin omitidas. De ellas 40, 7 y 6 son regresiones respectivamente. Rutas existentes intactas; `git diff --check` sin errores.

En una tanda intermedia: 6/9 IT (fallaron un alta Orders de preparación, un DDL Reports y la preparación de la prueba de cancelación de Orders), sin causa confirmada. La confirmación 9/9 no cambió fixtures, timeouts ni presupuestos. No se ejercitó S3 real.
