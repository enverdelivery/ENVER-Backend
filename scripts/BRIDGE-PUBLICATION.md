# Spec 014 — Publicación controlada de la bridge

La infraestructura de control vive en `main`; la aplicación proviene exclusivamente de `refs/heads/chore/spec-014-rollback-bridge` en `d59ca84922c5f6249233a01b9bda1a047fc22761`. El `ci.yml` en `main` es el adaptador manual de la matriz existente, no un nuevo trigger de `push` sobre el árbol incompleto de `main`. Los workflows/scripts que corren en `develop`, su política y el contrato final no cambian.

## Configuración administrativa pendiente (no aplicada por este cambio)

- Crear el entorno **`bridge-publication`**, con política custom de rama exacta **`main`** (sin tags), revisores requeridos independientes, sin autoaprobación y sin posibilidad de bypass administrativo. No modificar `development`.
- Proteger los workflows, scripts de control y la rama `main` mediante revisión; proteger la ref exacta de bridge contra avance, force-push y borrado durante la publicación. El flujo comprueba el tip remoto además de hacer checkout por SHA.
- Configurar `ENVER_PUBLISH_ENABLED` para el entorno sólo en la ventana autorizada. `scripts/deploy/iam/publisher-trust.json` es una **propuesta**, no estado AWS: reconciliarla por el canal administrado y verificar el subject OIDC del workflow **llamador**, entorno, evento e identidad inmutables antes de habilitar. No ampliar permisos del rol ni tocar confianza de deploy.

## Ejecución posterior, sólo con autorización

1. Despachar `ci.yml` desde `main` con `source_ref` y `source_sha` exactos. Comprueba ref y checkout, ejecuta la matriz de CI existente sin credenciales AWS e incorpora `bridge-ci-<run>-<attempt>` a la evidencia habitual. CI sólo produce OCI.
2. Sin mover `main`, despachar `bridge-publication.yml` desde la misma revisión de control con `ci_run_id` y `ci_attempt`. Hardening comprueba el run CI antes de usar su OCI, ejecuta sus gates existentes y sólo el job de publicación usa el entorno dedicado y OIDC. El SHA de control no se usa como SHA del código construido.
3. Acreditar el tag `candidate-<source_sha>-<ci_run_id>-<ci_attempt>`, el digest remoto igual al OCI, y el artefacto propio `approved-candidate-<hardening_run>-<hardening_attempt>` con `classification=bridge`. No se reutiliza la aprobación de PR #34. Si cambia `main` o la ref fuente, detener; no sustituir artefactos.

El resolver normal de `develop` permanece sin cambios y no admite este artefacto. Uso como candidato staged o retorno: requiere una revisión de admisión explícita, pin del digest aprobado, inventario CLEAN revalidado y gates A/B separados. Este tooling no implementa ni autoriza esos cambios de despliegue.
