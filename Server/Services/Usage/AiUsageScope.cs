using Microsoft.EntityFrameworkCore;
using Server.Data;

namespace Server.Services.Usage
{
    /// <summary>
    /// A quien se apunta el gasto de las llamadas a IA que se hagan mientras este abierto. Es
    /// ambiental para no pasar tenant y pipeline por todas las capas hasta el proveedor; sin
    /// ninguno abierto, la llamada no se registra.
    /// </summary>
    public sealed class AiUsageScope : IDisposable
    {
        private static readonly AsyncLocal<AiUsageScope?> Ambient = new();

        private readonly AiUsageScope? _previous;

        public string Tenant { get; }
        public string Source { get; }
        public Guid? ProjectId { get; }
        public Guid? ExecutionId { get; }

        private AiUsageScope(string tenant, string source, Guid? projectId, Guid? executionId)
        {
            Tenant = tenant;
            Source = source;
            ProjectId = projectId;
            ExecutionId = executionId;
            _previous = Ambient.Value;
            Ambient.Value = this;
        }

        public static AiUsageScope? Current => Ambient.Value;

        public static AiUsageScope Begin(string tenant, string source, Guid? projectId = null, Guid? executionId = null) =>
            new(tenant, source, projectId, executionId);

        /// <summary>Para los servicios que reciben el contexto ya abierto y no el nombre del tenant.</summary>
        public static AiUsageScope? Begin(UserDbContext db, string source, Guid? projectId = null) =>
            db.Database.IsRelational() ? Begin(db.Database.GetDbConnection().Database, source, projectId) : null;

        public void Dispose() => Ambient.Value = _previous;
    }
}
