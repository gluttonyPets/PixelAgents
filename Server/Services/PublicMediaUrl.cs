namespace Server.Services;

/// <summary>
/// URL base con la que se construyen los enlaces a ficheros que descargan servicios
/// externos (Buffer, Shopify, el modulo Directorio...): <c>/api/public/files</c>,
/// <c>/api/public/buffer-image</c> y <c>/api/public/directory</c>.
///
/// Va aparte de <c>BaseUrl</c> (la del panel) porque Buffer solo descarga de los
/// puertos 80 y 443: los ficheros se exponen en el 80 con un nginx que solo deja
/// pasar esas rutas, mientras el panel sigue en su puerto. Si no se configura
/// <c>PublicMediaBaseUrl</c> se usa <c>BaseUrl</c> y despues <c>AllowedOrigin</c>,
/// como antes.
/// </summary>
public static class PublicMediaUrl
{
    public static string BaseUrl(IConfiguration configuration) =>
        (FirstNonEmpty(
            configuration["PublicMediaBaseUrl"],
            configuration["BaseUrl"],
            configuration["AllowedOrigin"]) ?? "").TrimEnd('/');

    /// <summary>
    /// True si la URL lleva un puerto distinto de 80/443. Buffer rechaza esas URLs
    /// sin llegar a descargarlas ("Image could not be read from its URL").
    /// </summary>
    public static bool UsesNonStandardPort(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Port is not (80 or 443);

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
