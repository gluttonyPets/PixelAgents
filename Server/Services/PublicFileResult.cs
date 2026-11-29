namespace Server.Services;

/// <summary>
/// Respuesta de los endpoints publicos de ficheros (<c>/api/public/files/...</c> y
/// los del Directorio), que descargan servicios externos sin autenticar: Buffer,
/// TikTok, Shopify...
///
/// Se sirve el fichero desde disco en streaming y con soporte de <c>Range</c>
/// (<c>Accept-Ranges: bytes</c> y 206 Partial Content). Los descargadores de video
/// piden el fichero por trozos; sin rangos Buffer rechazaba los videos con
/// "Video could not be read from its URL". Ademas, asi no se carga el fichero
/// entero en memoria (un video pesa decenas de MB).
///
/// Se marca <c>inline</c> y no como adjunto porque los validadores de URL externos
/// rechazan las respuestas de descarga.
/// </summary>
public static class PublicFileResult
{
    public static IResult Create(HttpContext httpContext, string fullPath, string contentType)
    {
        httpContext.Response.Headers.ContentDisposition = "inline";
        return Results.File(
            Path.GetFullPath(fullPath),
            contentType,
            lastModified: File.GetLastWriteTimeUtc(fullPath),
            enableRangeProcessing: true);
    }
}
