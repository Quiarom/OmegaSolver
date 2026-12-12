using OmegaSolver.Core;

namespace OmegaSolver.Services;

/// <summary>
/// Deteccion de gestion corporativa (MDM): port de PolicyGate de la V5 Windows.
/// La beta bloquea acciones agresivas cuando el Mac esta gestionado, asi que
/// este servicio se consulta ANTES de las operaciones destructivas.
/// </summary>
public static class MacPolicy
{
    /// <summary>profiles status -type enrollment: true si hay MDM/gestion corporativa.</summary>
    public static Task<bool> IsManagedAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            OmegaLog.Write("[MacPolicy] IsManagedAsync inicio");
            try
            {
                var r = MacShell.RunSync("profiles status -type enrollment", 15_000);
                string output = r.Output.Trim();
                bool managed = r.Success && HasEnrollment(output);
                OmegaLog.Write($"[MacPolicy] IsManagedAsync fin: managed={managed} ({output})");
                return managed;
            }
            catch (Exception ex)
            {
                OmegaLog.Exception("MacPolicy.IsManagedAsync", ex);
                return false;
            }
        }, ct);
    }

    /// <summary>Texto del estado (para el panel Sistema).</summary>
    public static Task<string> StatusReportAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            OmegaLog.Write("[MacPolicy] StatusReportAsync inicio");
            try
            {
                var r = MacShell.RunSync("profiles status -type enrollment", 15_000);
                string raw = r.Success ? r.Output.Trim() : $"({r.Output.Trim()})";
                bool managed = r.Success && HasEnrollment(raw);

                string interpretation = managed
                    ? MacLoc.L("Beta_Enterprise_Warn")
                    : SvcUtil.L3(
                        "No se detecto gestion MDM/empresarial: Mac personal.",
                        "No MDM/enterprise management detected: personal Mac.",
                        "Sem detecção de gerenciamento MDM/empresarial: Mac pessoal.");

                string report = raw + "\n\n" + interpretation;
                OmegaLog.Write($"[MacPolicy] StatusReportAsync fin: managed={managed}");
                return report;
            }
            catch (Exception ex)
            {
                OmegaLog.Exception("MacPolicy.StatusReportAsync", ex);
                return MacLoc.L("Run_Fail").Replace("{0}", "?") + "\n" + ex.Message;
            }
        }, ct);
    }

    private static bool HasEnrollment(string output)
    {
        foreach (string line in output.Split('\n'))
        {
            int separator = line.IndexOf(':');
            if (separator < 0) continue;

            string field = line[..separator].Trim();
            if (!field.Equals("MDM enrollment", StringComparison.OrdinalIgnoreCase) &&
                !field.Equals("Enrolled via DEP", StringComparison.OrdinalIgnoreCase) &&
                !field.Equals("Enrolled", StringComparison.OrdinalIgnoreCase))
                continue;

            string value = line[(separator + 1)..].Trim();
            if (value.Equals("Yes", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("Yes (", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
