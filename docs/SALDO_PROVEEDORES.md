# Saldo y estado de las cuentas de proveedores

La app comprueba las claves de Configuracion > API Keys y los tokens de Buffer de
Configuracion > Redes sociales. El estado de cada una se ve ahi y en la pagina Uso
(`USO_Y_COSTES.md`).

## Cuando avisa

El aviso de todas las pantallas sale solo si la cuenta esta sin saldo o caducada **y** la
necesita un pipeline con la programacion activa: es decir, si su proxima ejecucion va a
fallar. Dice que pipeline es y a que hora le toca. `ScheduledAccounts` decide que cuentas
necesita cada pipeline programado:

- las claves de sus modulos activos y no saltados, y las de sus sub-pipelines;
- las del motor de tematicas, o la del planificador si rellena la cola solo;
- la que usa el modulo condicional cuando evalua con IA;
- la cuenta de Buffer de la red en la que publica (todas las del pipeline con Estadisticas).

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
**Gasto 30 dias** que sale junto al estado: suma el coste estimado de las llamadas hechas
con esa clave desde PixelAgents.

La clave de ElevenLabs necesita el permiso **User: Read**. Sin el, la cuenta sale como
"Sin comprobar". Search Console, Google Drive, Amazon Seller, Shopify y Telegram no se
comprueban.

## Estados

- `ok`: responde bien.
- `low`: queda menos del 10 % del limite (solo ElevenLabs, el unico que da el limite). No
  levanta aviso: las ejecuciones todavia funcionan.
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
