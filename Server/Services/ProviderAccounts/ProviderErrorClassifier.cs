using Server.Models;

namespace Server.Services.ProviderAccounts
{
    /// <summary>
    /// Reconoce en el texto de error de un proveedor si el fallo es de la cuenta (sin
    /// saldo, clave caducada) y no de la peticion. Un limite de peticiones por minuto
    /// no cuenta: se pasa solo, y avisar de el como "sin saldo" seria una falsa alarma.
    /// </summary>
    public static class ProviderErrorClassifier
    {
        // La clave es valida pero no tiene ese permiso: ni caducada ni sin saldo. Va
        // primero porque algunos proveedores lo envuelven en un "authentication_error".
        private static readonly string[] PermissionMarks =
            ["missing_permissions", "missing scope", "insufficient permissions"];

        private static readonly string[] DepletedMarks =
        [
            "insufficient_quota", "billing_hard_limit_reached", "spend_limit_exceeded", // OpenAI
            "credit balance is too low", "billing_error",                               // Anthropic
            "prepayment credits are depleted",                                          // Gemini
            "used all available credits", "monthly spending limit",                     // xAI
            "quota_exceeded",                                                           // ElevenLabs
            "not enough api tokens",                                                    // Leonardo
        ];

        private static readonly string[] ExpiredMarks =
        [
            "invalid_api_key", "incorrect api key", "account_deactivated", "billing_not_active",
            "invalid x-api-key", "organization has been disabled",
            "api_key_invalid", "api key not valid", "api key expired",
            "payment_issue", "detected_unusual_activity",
            "access token is not valid", "token de buffer no valido",
        ];

        /// <summary>
        /// <see cref="ProviderAccountState.Depleted"/>, <see cref="ProviderAccountState.Expired"/>
        /// o null si el error no dice nada de la cuenta.
        /// </summary>
        public static string? Classify(string? error)
        {
            if (string.IsNullOrWhiteSpace(error) || HasAny(error, PermissionMarks)) return null;
            if (HasAny(error, DepletedMarks)) return ProviderAccountState.Depleted;
            if (HasAny(error, ExpiredMarks)) return ProviderAccountState.Expired;
            return null;
        }

        public static bool IsMissingPermission(string error) => HasAny(error, PermissionMarks);

        private static bool HasAny(string text, string[] marks) =>
            marks.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
    }
}
