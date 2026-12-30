namespace Server.Models
{
    /// <summary>
    /// Ultimo estado conocido de la cuenta que hay detras de una credencial: saldo,
    /// suscripcion y validez de la clave. Ver docs/SALDO_PROVEEDORES.md.
    /// </summary>
    public class ProviderAccountStatus
    {
        /// <summary>Id de la <see cref="ApiKey"/> o de la <see cref="SocialConnection"/>.</summary>
        public Guid SourceId { get; set; }

        /// <summary>Uno de <see cref="ProviderAccountState"/>.</summary>
        public string State { get; set; } = ProviderAccountState.Unknown;

        public string? Message { get; set; }

        /// <summary>Saldo restante, solo si la API del proveedor lo informa.</summary>
        public long? Remaining { get; set; }
        public long? Limit { get; set; }
        public string? Unit { get; set; }
        public string? Plan { get; set; }
        public DateTime? RenewsAt { get; set; }
        public DateTime CheckedAt { get; set; }
    }

    public static class ProviderAccountState
    {
        public const string Ok = "ok";
        /// <summary>Queda poco saldo.</summary>
        public const string Low = "low";
        /// <summary>Sin saldo o limite de gasto alcanzado.</summary>
        public const string Depleted = "depleted";
        /// <summary>Clave no valida o suscripcion caducada, impagada o deshabilitada.</summary>
        public const string Expired = "expired";
        /// <summary>No se ha podido comprobar: no es un problema de la cuenta.</summary>
        public const string Unknown = "unknown";

        /// <summary>La cuenta necesita atencion: se vuelve a comprobar antes.</summary>
        public static bool IsAlert(string? state) => state is Low or Depleted or Expired;

        /// <summary>Las llamadas con esta cuenta van a fallar.</summary>
        public static bool Blocks(string? state) => state is Depleted or Expired;
    }
}
