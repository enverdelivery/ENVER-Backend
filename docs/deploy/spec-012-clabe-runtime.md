# Spec 012 — habilitación de CLABE en DEV

Procedimiento para aprobación posterior. No autoriza un cambio en AWS ni un despliegue. El digest anterior a este cambio no contiene el proveedor: reiniciarlo con el secret no habilita CLABE.

## Preparar sin abrir tráfico bancario

1. Aprobar el nuevo digest de la API y el paquete correspondiente del materializador. Registrar ambos y el retorno aprobado por host. Antes de activar, demostrar **TLS protegido en todos los saltos** que transporten la solicitud o respuesta bancaria (incluidos los saltos al origin y al backend). HTTPS sólo en el edge no satisface el requisito. Excluir capture de bodies en proxy, observabilidad y móvil. Asegurar direccionamiento determinista a A para las pruebas con fixtures y no enviar tráfico bancario de usuarios hasta que ambos hosts estén validados.
2. En Secrets Manager de `us-east-1`, crear `enver/dev/api/payment-details` con cifrado administrado por Secrets Manager (`aws/secretsmanager`). No crear una key o alias dedicado de KMS para este diseño. Generar fuera del repo, mediante custodia aprobada y CSPRNG, 32 bytes independientes para la versión 1. Cargar el **texto del secret** directamente desde el canal de custodia, no desde argv, git, env, CLI debug, CloudWatch, ni archivos persistentes. Registrar sólo ARN completo y `VersionId` UUID (por ejemplo, el `ClientRequestToken` UUID en el alta).

```json
{"Enabled":true,"CurrentVersion":1,"Keys":{"1":"<32_BYTES_ALEATORIOS_EN_BASE64>"}}
```

3. Añadir al rol `enver-dev-api-runtime` únicamente `secretsmanager:GetSecretValue` sobre `<SECRET_ARN>` exacto. Con `aws/secretsmanager` no se añade `kms:*` al rol. No cambiar trust, permisos de despliegue ni ninguno de los cuatro pins preexistentes.
4. En **A**, preparar el nuevo paquete y, en el wrapper protegido de materialización, ampliar **sólo la invocación** existente (mantener el entorno aislado, permisos y overlay actual):

```sh
/opt/enver/runtime-config/current/Enver.RuntimeConfig.Materializer --materialize \
  --payment-key-secret '<SECRET_ARN>' '<VERSION_ID_UUID>'
```

El ARN debe corresponder a `arn:aws:secretsmanager:us-east-1:926925605666:secret:enver/dev/api/payment-details-<SUFIJO_6>`. El materializador exige coincidencia de ARN y versión de la respuesta, valida el anillo y lo proyecta bajo `PaymentDetailsEncryption` en `/run/enver/appsettings.Runtime.json`. No editar el JSON efímero a mano ni colocar la sección en `/tmp/enver-api.env`. Mantener el montaje de sólo lectura y `0600` en tmpfs. Sin pin no se materializa la sección; sin anillo válido la API falla cerrada con `503`. Si el pin explícito falla, `ExecStartPre` no debe proseguir.

## Canario A → B

1. Con autorización separada, seleccionar el nuevo digest sólo en A mediante el controlador aprobado. Reiniciar **únicamente A** vía la unidad `enver-api.service` según ese procedimiento. Verificar digest seleccionado y `curl -fsS http://127.0.0.1:8080/health` → `Healthy` en A. Comprobar A y B `healthy` en el target group; no aceptar sólo la señal del balanceador como prueba funcional.
2. Con cuentas y datos **sintéticos autorizados**, sobre el canal TLS dirigido a A: GET propio sin fila → `404`; PUT sintético → `200` enmascarado; GET propio → `200` enmascarado; segundo PUT → `200` con los nuevos últimos cuatro. GET del solicitante de una entrega activa → `200` con el par completo **sólo para él**; usar fixture autorizado ya existente sin cambiar Delivery. Comprobar `404` para tercero y pedido fuera de ventana, `401` sin JWT, `400` con CLABE inválida. No imprimir el par ni capturarlo en evidencia; registrar sólo HTTP, forma de respuesta y `traceId` si aplica.
3. Para persistencia, repetir GET tras otro arranque aprobado de A con el mismo pin y versión, y después DELETE propio sin bytes → `204` sin bytes. Repetir GET propio y GET por pedido tras eliminar → `404`; DELETE repetido puede devolver `204`. Fallos de secret/llave/tag se prueban con fixtures aislados, no alterando el secret ni documentos reales en DEV.
4. Si A falla, no tocar B. Volver a la imagen y wrapper previamente aprobados en A sin el pin nuevo, validar salud y preservar los datos cifrados y sus claves. No retirar versiones con datos que aún las referencian. Si A pasa, obtener la autorización separada de B; repetir con el mismo anillo, validar también A, comprobar ambos `healthy` y sólo entonces declarar `4/4 MOBILE READY`.
