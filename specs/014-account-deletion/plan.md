# Plan 014 — Eliminación de cuenta y purga de datos personales

**v0.2.0 · Incremento síncrono local.** [Spec](spec.md) · [Tareas](task.md). Sin worker, cola, jobs, DDL de jobs ni endpoints de seguimiento. No autoriza DEV.

## 1. Mecanismo mínimo (PLD-DELACC-01)

`AccountDeletionController` reutiliza Bearer normal, `ProblemDetails`, presupuesto acotado y el `sub` del JWT validado. `AccountDeletionService` separa admisión de purge. `MongoAccountDeletionStore` lee estado de cuenta y detecta entregas con `ownerId` o `rescuerId` y estado activo; el primer bloque no altera Orders. Su etapa privada elimina perfil, pago cifrado y grant/eventos por UUID dentro de una transacción proporcionada por el futuro orquestador síncrono. No accede a claves de pago ni descifra. DI deja sin registrar el puerto de purge completo; una solicitud admisible devuelve `503`, sin ejecutar la etapa privada. `204` se acredita en pruebas del contrato con un doble, no con purge real.

## 2. Admisión y carreras (PLD-DELACC-02)

**Bloque 2 (implementación parcial):** el documento de cuenta es el punto de conflicto. Los escritores acoplados validan `Active` y avanzan `updatedAt` un milisegundo en la misma transacción; Accept participa por dueño y rescatista. `TryLockAsync` vuelve a consultar entregas en esa frontera y cambia `status` a `DeletionLocked`; repetir sobre ese estado no reabre ni reescribe. El valor adicional distingue un cierre reintentable de `Disabled`, sin agregar campos BSON. Requiere binarios compatibles antes de poder escribir el nuevo valor. Política normal: después de Valkey, lectura Mongo primaria linealizable por sujeto; `401` para bloqueado/ausente, salvo Logout y el DELETE propio de cuenta bloqueada (sin bypass de revocación para DELETE). Sin TTL para bloquear la cuenta ni barrido de `jti`; tras eliminarla, la ausencia deniega. El host todavía no llama a `TryLockAsync` desde HTTP. Pendientes cobertura de todos los escritores, regresión y `explain` de la consulta de entrega antes de habilitar.

## 3. Purge completo en la solicitud (PLD-DELACC-03)

**Estabilización de admisión:** si el commit del bloqueo es incierto, no se repite la transacción. Con presupuesto disponible se hace una lectura primaria linealizable: sólo `DeletionLocked` confirmado se acepta; otro resultado es no disponible (`503` cuando se conecte al flujo final). El DELETE exacto de una cuenta ya bloqueada puede reintentarse con JWT vigente y no revocado aunque ya no sea reciente. Un JWT expirado según la validación existente no inicia otra solicitud (`401`); una solicitud ya autorizada conserva su identidad interna durante su propio presupuesto. No hay reapertura automática ni recuperación externa. Se acepta que la expiración limite reintentos posteriores, sin invalidar un `204` confirmado por la solicitud ya admitida; no autoriza bypass y `401` no acredita purge.

Aplicar la matriz de [Spec §3–4](spec.md): separar publicación propia exclusiva de relaciones compartidas, desidentificar por pedido sin nuevos campos BSON y mantener sólo historial estructural. Repetir eliminaciones sin recreación; no deducir éxito de ACK incierto sin confirmación de completitud. Confirmar invalidación de sesiones por sujeto y eliminar credenciales al concluir. Preservar marcadores Valkey hasta TTL; ninguna acción DynamoDB.

S3 no comparte la transacción Mongo. Antes de habilitar, definir cómo retener referencias mínimas para reintento sin volver a exponer PII, impedir/drenar firmas y escrituras ya admitidas y confirmar ausencia de versiones de objetos exclusivos. No borrar un objeto de contraparte aún referenciado ni tratar `403` como ausencia. Una URL vigente o un resultado incierto puede impedir terminar dentro de la solicitud: devolver `503`, nunca un `204` parcial. Sin servicios externos nuevos ni acceso AWS en este bloque.

## 4. Verificación y gate (PLD-DELACC-04)

Bloque 1: Unit de política/preflight, Security HTTP real con Bearer y doble de purge, Mongo local para ambos roles y repetición del borrado privado. Siguientes bloques: carreras con dos hosts, ACK incierto, compatibilidad de BSON, integridad de historial, S3 sintético con versionado/carga tardía y regresión de las 29 rutas. No tocar los tres archivos locales G-ENR-05. Antes de habilitar: confirmar retención/restore, permisos y drenaje S3, y descartar escritores legacy; sin Android, AWS ni despliegue por este cambio.
