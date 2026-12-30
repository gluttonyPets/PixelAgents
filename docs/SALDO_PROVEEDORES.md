# Saldo y estado de las cuentas de proveedores

La app comprueba las claves de Configuracion > API Keys y los tokens de Buffer de
Configuracion > Redes sociales, y muestra un aviso en todas las pantallas cuando una
cuenta se queda sin saldo, le queda poco o ha caducado.

## Que se puede saber de cada proveedor

| Proveedor  | Como se comprueba                       | Saldo restante | Coste |
|------------|-----------------------------------------|----------------|-------|
| ElevenLabs | `GET /v1/user/subscription`             | Si, con limite, plan y fecha de renovacion | Gratis |
| Leonardo   | `GET /me`                               | Si, tokens de API (`apiSubscriptionTokens` + `apiPaidTokens`) | Gratis |
| OpenAI     | Embedding de una palabra                | No             | Un token |
| Anthropic  | Mensaje con `max_tokens: 1`             | No             | Unos tokens |
| Gemini     | `generateContent` con un token de salida | No            | Unos tokens |
| xAI        | `GET /v1/api-key` y un chat de un token | No             | Unos tokens |
| Buffer     | Consulta `account { id }`               | No aplica      | Una peticion de su cuota |

Donde pone "No", el proveedor no da el saldo con una API key normal: solo se sabe que
se ha agotado porque rechaza la llamada. Para esas cuentas orienta el
**Gasto 30 dias** que sale junto al estado: suma el coste estimado de los pasos de pipeline hechos con esa clave
(no incluye agentes, asistentes de prompts ni lo que se gaste fuera de PixelAgents).

La clave de ElevenLabs necesita el permiso **User: Read**. Sin el, la cuenta sale como
"Sin comprobar". Search Console, Google Drive, Amazon Seller, Shopify y Telegram no se
comprueban.

## Estados

- `ok`: responde bien.
- `low`: queda menos del 10 % del limite (solo ElevenLabs, el unico que da el limite).
- `depleted`: sin saldo o limite de gasto alcanzado.
- `expired`: clave no valida, o suscripcion impagada o deshabilitada.
- `unknown`: no se ha podido comprobar (red, limite de peticiones, falta de permiso). No
  avisa, y no borra un aviso que ya estuviera abierto.

## Cuando se comprueba

- `ProviderAccountBackgroundService`: cada 3 h, o cada 30 min si la cuenta tiene un aviso
  abierto, para que desaparezca solo al recargar saldo.
- Al fallar un paso de un pipeline: si el error es de la cuenta
  (`ProviderErrorClassifier`), el aviso se levanta en ese momento.
- Al guardar una clave y con el boton "Comprobar saldo".

El navegador lee el estado guardado (`ProviderAccountStatuses`) cada 2 minutos; leerlo no
llama a los proveedores.

## Anadir un proveedor

Un caso en `ProviderAccountChecker.CheckAsync`, su nombre en `Supported` y, si sus errores
de saldo son propios, las marcas en `ProviderErrorClassifier`.
