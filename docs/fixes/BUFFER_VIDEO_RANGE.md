# Fix: Buffer no podía leer los vídeos ("Video could not be read from its URL")

> Estado: **resuelto** · Fecha: 2026-11-29 · Área: `Server/Services/PublicFileResult.cs`, `Server/Program.cs` (`/api/public/files/...` y ficheros del Directorio)

## Problema

El módulo **Publicar** (Buffer → TikTok) fallaba con un vídeo recién generado:

```
[Buffer API] Status: 200 | Response: {"data":{"createPost":{"message":"Invalid post: Video could not be read from its URL."}}}
```

El resto del pipeline (clips, montaje, subtítulos) había terminado bien y el fichero
existía. Buffer respondía 200 pero con un `MutationError`.

## Causa

El endpoint público `/api/public/files/{tenant}/{executionId}/{fileId}/{fileName}`
leía el fichero entero en memoria (`File.ReadAllBytesAsync`) y lo devolvía sin
soporte de rangos: ni `Accept-Ranges: bytes` ni respuestas `206 Partial Content`.
Los descargadores de vídeo piden el fichero por trozos (`Range: bytes=...`) y lo dan
por ilegible si el servidor no lo permite. Con imágenes no se notaba porque se
descargan de una vez.

## Solución

`PublicFileResult.Create` sirve el fichero desde disco en streaming con
`enableRangeProcessing: true` y `Last-Modified`, manteniendo `Content-Disposition:
inline`. La usan el endpoint de ficheros de ejecución y el de ficheros del
Directorio. HEAD sigue funcionando: devuelve las mismas cabeceras sin cuerpo.

Esto no bastaba: Buffer confirmó después que desde noviembre de 2026 rechaza
cualquier URL que no esté en el puerto 80 o 443, y la nuestra iba por el 8080. Ver
`docs/BUFFER_SETUP.md`, sección "Puerto de los ficheros".

## Verificación

- Tests: `Server.Tests/Video/PublicFileResultTests.cs` (GET completo, GET con
  `Range` → 206 y HEAD sin cuerpo).
- Manual, desde fuera de la red del servidor:
  ```bash
  curl -s -o /dev/null -D - -H "Range: bytes=0-1023" "<URL del log de Publicar>"
  # Esperado: HTTP 206, Accept-Ranges: bytes, Content-Range: bytes 0-1023/<tamaño>
  ```
