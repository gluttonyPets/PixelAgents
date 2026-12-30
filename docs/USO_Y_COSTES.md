# Uso y costes

La página **Uso** (`/uso`, `GET /api/usage`) enseña lo que gasta cada proveedor de IA: saldo
de sus claves, gasto, tokens, llamadas, modelos, evolución y reparto por pipeline y origen.

## De dónde salen los datos

Cada llamada a un proveedor deja una fila en `AiUsageRecords`, también las que fallan. Las
apunta `UsageRecordingProvider`, que `AiProviderRegistry` pone alrededor de todos los
proveedores, así que un módulo nuevo queda contado sin hacer nada.

El tenant y el pipeline a los que se apunta los da `AiUsageScope`. Lo abren el ejecutor de
pipelines, el planificador, el asistente de prompts, el aprendizaje, los agentes y la prueba
de voz. **Quien llame a un proveedor desde un sitio nuevo tiene que abrirlo**: sin ámbito, la
llamada no se registra.

Los subtítulos llaman a ElevenLabs sin pasar por el registro y se apuntan en su handler.

Las filas no tienen claves foráneas: borrar un pipeline o una clave no borra su gasto.

## Qué significa el gasto

Es una estimación en dólares con las tarifas de `PricingCatalog`, no la factura. No cuenta:

- lo gastado con la misma clave fuera de PixelAgents;
- el descuento de los tokens en caché ni el precio de las búsquedas web (se cuentan, no se suman);
- los modelos sin tarifa en el catálogo, que salen como "Sin tarifa conocida".

Leonardo es la excepción en vídeo: cuando su API dice lo que ha costado, se usa ese importe.

El saldo disponible es el de `SALDO_PROVEEDORES.md`: solo ElevenLabs y Leonardo lo informan.

## Historial anterior

Al crearse la tabla se rellena una vez con los pasos de pipeline que ya había
(`TenantDbContextFactory`): su coste y, en los módulos de texto, sus tokens. Imágenes,
caracteres, segundos y llamadas de agentes y asistentes solo constan desde entonces.
