# Motor de temáticas

Un pipeline puede tener asignado **otro pipeline como motor**: cuando su cola del
planificador se queda vacía, le pide temáticas y encola las que devuelva. Se configura en
Planificador > Motor.

## Circuito

1. `ThemeEngineBackgroundService` revisa cada 30 s los `ThemeEngines` con `AutoRefill` cuyo
   pipeline no tiene ningún `PlannedPrompt` pendiente (da igual quién gastó o borró el último).
   Si a la hora de una ejecución programada la cola sigue vacía, el scheduler lo pide él mismo
   y espera a la respuesta. "Pedir N ahora" lo pide aunque queden pendientes.
2. `ThemeEngineService` ejecuta el motor con una **petición** como entrada de su módulo de
   Inicio: contexto del pipeline, cuántas temáticas, indicaciones, y lo que no debe repetir
   (cola reciente e historial).
3. El executor añade el **contrato de salida** a los módulos de texto terminales del motor
   (`outputContract`), así que no hay que escribirlo en ningún prompt.
4. La respuesta se valida y lo que cumple va al final de la cola.

Solo hay una petición a la vez por pipeline.

## Formato de la respuesta

```json
{"prompts": [
  {"tema": "título corto", "prompt": "descripción de la pieza", "variables": {"clave": "valor"}}
]}
```

- `tema` y `prompt` son obligatorios. `variables` admite solo las declaradas en el pipeline
  principal; las demás se ignoran.
- También se acepta la lista suelta (`[...]`) y el JSON dentro de una valla markdown.
- Se descarta, con su motivo a la vista en el panel, lo que no tiene los dos campos, repite un
  tema o pasa del número pedido. Si no queda nada válido, la petición cuenta como fallida.

El botón "Ver qué recibe y qué debe devolver" enseña la petición y el contrato reales.

## Qué pipeline puede ser motor

Necesita un módulo de Inicio y alguno más, y no puede tener módulos que esperen a una persona
(Interaction, Checkpoint), ser el propio pipeline ni contenerlo como sub-proyecto. Conviene
que termine en un módulo de texto: es el único que recibe el contrato.

## Proponer según lo que ha funcionado

Añade al motor el módulo [Estadísticas](ESTADISTICAS_BUFFER.md) y conéctalo al de Texto que
propone los temas: recibe lo publicado en los últimos 30 días, de lo más visto a lo menos visto
y con su tema. Asigna en Ajustes > Redes sociales **del motor** la misma cuenta que usa el
pipeline principal.

## Si falla

El error queda en el panel y no se vuelve a pedir solo hasta pasadas 6 h
(`ThemeEngineService.RetryDelay`); guardar la configuración o pulsar "Pedir" lo reintenta ya. Una ejecución
programada también lo reintenta: si vuelve a fallar se salta (con el motivo en "Ultima omitida") y,
si hay Telegram, se piden las temáticas por el chat.

Con motor asignado no se usan las temáticas automáticas de la IA (`AutoPlanTopics`), tampoco
como alternativa si el motor falla.
