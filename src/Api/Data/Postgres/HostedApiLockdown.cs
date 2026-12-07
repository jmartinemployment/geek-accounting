using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Api.Data.Postgres
{
    /// <summary>
    /// Supabase publishes the <c>public</c> schema through its Data API and, by default, grants the <c>anon</c> and
    /// <c>authenticated</c> API roles full rights on every new table there. AccountGo never uses that API, so take those
    /// rights away on AccountGo tables and turn on row-level security as a second barrier. The API connects as
    /// the table owner, which RLS does not restrict. Does nothing on a Postgres without those roles.
    /// Only AccountGo model tables are touched, so GeekOAuth and other public tables in the same database stay intact.
    /// </summary>
    public static class HostedApiLockdown
    {
        private static readonly Regex SafeIdent = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

        public static void Apply(DbContext context, ILogger? logger = null) =>
            Apply(logger, context);

        public static void Apply(ILogger? logger, params DbContext[] contexts)
        {
            var tables = contexts
                .SelectMany(c => c.Model.GetEntityTypes())
                .Select(e => e.GetTableName())
                .Where(n => !string.IsNullOrEmpty(n) && SafeIdent.IsMatch(n!))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (tables.Count == 0 || contexts.Length == 0)
            {
                return;
            }

            var lockSql = @"
DO $$
DECLARE
    api_roles text;
    t text;
    names text[] := ARRAY[" + string.Join(", ", tables.Select(t => "'" + t + "'")) + @"];
BEGIN
    SELECT string_agg(quote_ident(rolname), ', ') INTO api_roles
    FROM pg_roles WHERE rolname IN ('anon', 'authenticated');
    FOREACH t IN ARRAY names LOOP
        IF api_roles IS NOT NULL THEN
            EXECUTE format('REVOKE ALL ON TABLE public.%I FROM %s', t, api_roles);
        END IF;
        IF EXISTS (
            SELECT 1 FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relname = t AND c.relkind = 'r' AND NOT c.relrowsecurity
        ) THEN
            EXECUTE format('ALTER TABLE public.%I ENABLE ROW LEVEL SECURITY', t);
        END IF;
    END LOOP;
END $$;";
#pragma warning disable EF1002
            contexts[0].Database.ExecuteSqlRaw(lockSql);
#pragma warning restore EF1002

            logger?.LogDebug("Hosted Data API access revoked on {Count} AccountGo tables (if present).", tables.Count);
        }
    }
}
