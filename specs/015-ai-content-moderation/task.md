# Tareas 015 — AI Content Moderation

## Registro de implementación local

- El worktree separado se creó limpio desde `origin/develop` actualizado, SHA `65301218e49b76eab19f81884705bb3029a296e9`. Coincide con el SHA de diseño; no hubo delta de compatibilidad en la base. Los tres borradores se cotejaron byte a byte por hash al copiarlos.
- El flujo local incorpora los adaptadores Bedrock y Rekognition, fakes de prueba, recibos Mongo, lease, publicación transaccional y firma por versión. El ID compuesto de Mongo asegura unicidad por titular y clave; las consultas de reconciliación usan primario/mayoría. No se reutilizan aprobaciones parciales.
- Configuración implementada: `AiModeration:Enabled`, `PolicyVersion`, `Text:Provider`, `Text:Region`, `Text:GuardrailIdentifier`, `Text:GuardrailVersion`, `Image:Provider`, `Image:Region`, `Image:ModelVersion`, `Image:MinConfidence`. En contenedor se leen del JSON de arranque protegido, sin completar campos desde fuentes anteriores. No configurar ni activar en AWS en esta fase.
- El checklist y la matriz que siguen son la propuesta original, no una certificación. Siguen abiertos los controles de admisión distribuida y circuitos, la calificación del modelo/taxonomía y la retención, el saneamiento de huérfanos y pruebas operativas de restore, y la barrera A/B de Create y rollback.

### Línea base compatible para retorno (preparación local)

- La línea base de retorno candidata es **este mismo binario compatible con `AiModeration.Enabled=false`**, no el SHA previo a Spec 015. `OrderDocument` declara `moderatedMediaVersion` como opcional y conserva el rechazo de campos desconocidos; el retorno sigue firmando la versión exacta y purga `orderModerationReceipts`. No se permite volver al binario estricto anterior una vez que haya datos nuevos.
- Antes del primer Create moderado, instalar y verificar esa línea base apagada en **ambos** hosts y drenar los Create en vuelo del binario previo. No mezclar el binario previo sin moderación con uno habilitado. Solo después, y con autorización separada, `api-a` puede habilitarse; `api-b` permanece compatible y apagado. Apagado devuelve `503` para Create nuevo, pero deja pasar replay confirmado, lecturas y continuación de Delivery. Ante rollback, retornar a la línea base compatible apagada y drenar las peticiones ya admitidas; no borrar campos ni recibos para volver al SHA previo.
- El materializador genera `AiModeration` apagado por defecto. La opción explícita `--enable-ai-moderation <policyVersion> <guardrailId> <guardrailVersion> <minConfidence>` se agrega al final de `--materialize`, con o sin los argumentos existentes del pin de CLABE. No usa credenciales adicionales ni variables de entorno para habilitar. Ambos proveedores usan la región de Media desde `Text:Region` e `Image:Region`; `Image:ModelVersion` es `7.0`, única taxonomía implementada.
- Quedan pendientes compilar y acreditar las pruebas, identificar el artefacto exacto del baseline, verificar rutas/targets A y B, drenaje, contratos de rollback y capacidades de S3. Esta nota no autoriza materializar, desplegar ni activar en hosts.

## Checklist de diseño

**Checklist original, previo a la implementación local.** [Spec](spec.md) · [Plan](plan.md). Los gates operativos requieren autorización separada.

- [ ] **T-MOD-001 — Revisión de contrato y privacidad:** aprobar alcance de texto, `422`, política/retención y activación; cerrar DEC-MOD-01 a 04 según su gate. AC-MOD-01/02/04/05.
- [ ] **T-MOD-002 — Caracterización de baseline:** verificar gramática, presupuesto, fingerprint, ACL, proyecciones, upload/copy y replay actuales; documentar inventario anterior. Depende de 001 y autorización de pruebas. AC-MOD-02/03.
- [ ] **T-MOD-003 — Recibo y fence:** diseñar e implementar colección/índices, lease CAS, transacción de publicación, reconciliación y verificación de purga/restore. Depende de 001–002. AC-MOD-01/03/05.
- [ ] **T-MOD-004 — Media interna versionada:** preservar presign/PUT; probar identidad inmutable, firma de la versión exacta, adjunto vinculado y limpieza de huérfanos. Incluir objetos legacy/null y rechazo de sustituciones. Depende de 002–003 y DEC-MOD-02. AC-MOD-01/03/05.
- [ ] **T-MOD-005 — Puertos, adaptadores y fakes:** Bedrock/imagen, parsing cerrado, política versionada, errores, presupuesto, rate/bulkhead y observabilidad sin datos. Depende de 001–002. AC-MOD-01/04/05.
- [ ] **T-MOD-006 — Integración Create:** conectar orquestador/flag, mapeo HTTP y DTO intacto; conservar replay, sin nuevas rutas. Depende de 003–005. AC-MOD-01/02/03/04.
- [ ] **T-MOD-007 — Unit/security e integración local:** fakes deterministas, HTTP y Mongo réplica; validar matriz siguiente sin AWS. Depende de 006. AC-MOD-01 a 05.
- [ ] **T-MOD-008 — Evidencia de compatibilidad y handoff:** verificar regresión, documentar estados UI, claves y errores; no actualizar mobile ni su contrato vigente antes de aprobar el nuevo comportamiento. Depende de 007. AC-MOD-02/04.
- [ ] **T-MOD-009 — Calificación operativa futura:** permisos mínimos y S3 versionado, política, cuotas/costes, latencia, gate A/B, barrera y rollback. Sandbox/DEV sólo con autorización cloud, identidad aprobada y fixtures sintéticos. Depende de 007–008. AC-MOD-04/05.

## Matriz de evidencia futura

| Criterio → tareas | Unit / fakes | Security / integración | Estado |
| --- | --- | --- | --- |
| AC-MOD-01 → 004–007 | Texto permitido/rechazado; con/sin instrucciones; nombre exacto; sin foto cero llamadas de imagen; foto aprobada/rechazada en umbral | `201` sólo tras ambos positivos cuando hay foto; carreras de sustitución de objeto/versión; feed, detalle y comandos no ven recibos | Pendiente |
| AC-MOD-02 → 002/006–008 | Mapping exacto: `422`, `503`, `404` reserva ausente, `409` no cargada, `500` inesperado | JWT ausente, vencido, revocado y otra cuenta; medios ajenos no exponen existencia; regresión Media/Orders/Delivery/Ratings/Reports/Reward/CLABE | Pendiente |
| AC-MOD-03 → 003–007 | Replay aprobado/rechazado, distinta huella, evidencia parcial vigente o inválida | Dos instancias, lease caducado con respuesta tardía, ACK perdido antes/después de commit, un solo pedido; pérdida de respuesta no duplica | Pendiente |
| AC-MOD-04 → 005–009 | Timeout texto/imagen, throttling, error proveedor, respuesta desconocida, circuito abierto, flag/config inválidos | No publicación automática ante indisponibilidad; `false` pausa nuevas creaciones y mantiene replay/lectura; coexistencia A/B y rollback cubiertos por barrera | Pendiente |
| AC-MOD-05 → 003–005/007/009 | Sanitización, ausencia de cargas sensibles en logs y recibo | Cuenta se bloquea durante lease/proveedor/commit, purga/restore, versiones huérfanas, privilegios mínimos y bucket privado | Pendiente |
