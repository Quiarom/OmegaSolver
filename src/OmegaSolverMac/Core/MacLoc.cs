using System.Reflection;
using System.Text;
using System.Text.Json;

namespace OmegaSolver.Core;

/// <summary>
/// Motor trilingue en tiempo real (ES/EN/PT) de la V5, reutilizado tal cual:
/// mismos strings.json + strings_v5.json embebidos y mismas claves. La unica
/// diferencia es donde se persiste el idioma (ruta Mac).
/// </summary>
public static class Loc
{
    private static readonly Dictionary<string, Dictionary<string, string>> Strings = Load();
    private static string _language = "ES";

    public static readonly string[] Languages = { "ES", "EN", "PT" };
    public static string LanguagePath => MacPaths.LanguagePath;
    public static string Language => _language;

    private static Dictionary<string, Dictionary<string, string>> Load()
    {
        var data = ReadResource("OmegaSolver.Resources.strings.json");
        if (data is null)
            return new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["ES"] = new(), ["EN"] = new(), ["PT"] = new()
            };

        var extra = ReadResource("OmegaSolver.Resources.strings_v5.json");
        if (extra is not null)
        {
            foreach (var (language, entries) in extra)
            {
                if (!data.TryGetValue(language, out var target))
                    data[language] = target = new Dictionary<string, string>();
                foreach (var (key, value) in entries) target[key] = value;
            }
        }
        return data;
    }

    private static Dictionary<string, Dictionary<string, string>>? ReadResource(string name)
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
            if (stream is null) return null;
            var data = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream);
            return data is { Count: > 0 } ? data : null;
        }
        catch { return null; }
    }

    public static string GetLanguage()
    {
        try
        {
            if (File.Exists(LanguagePath))
            {
                var saved = File.ReadAllText(LanguagePath).Trim().ToUpperInvariant();
                if (Strings.ContainsKey(saved)) return saved;
            }
        }
        catch { }
        return "ES";
    }

    public static void LoadSavedLanguage() => _language = GetLanguage();

    public static void SetLanguage(string language)
    {
        if (string.IsNullOrWhiteSpace(language)) return;
        language = language.Trim().ToUpperInvariant();
        if (!Strings.ContainsKey(language)) return;
        _language = language;
        try
        {
            Directory.CreateDirectory(MacPaths.StateDir);
            File.WriteAllText(LanguagePath, language, new UTF8Encoding(true));
        }
        catch { }
    }

    public static string Get(string key, params object?[]? args)
    {
        var text = key;
        if (Strings.TryGetValue(_language, out var lang) && key is not null && lang.TryGetValue(key, out var value))
            text = value;
        else if (Strings.TryGetValue("ES", out var es) && key is not null && es.TryGetValue(key, out var esValue))
            text = esValue;

        text = StripEmoji(text);

        if (args is { Length: > 0 })
        {
            try { return string.Format(text, args); }
            catch { return text; }
        }
        return text;
    }

    public static string StripEmoji(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var builder = new System.Text.StringBuilder(text.Length);
        bool changed = false;
        foreach (var rune in text.EnumerateRunes())
        {
            int value = rune.Value;
            bool strip = value is >= 0x1F000 and <= 0x1FAFF
                         or >= 0x2600 and <= 0x27BF
                         or >= 0x2B00 and <= 0x2BFF
                         or >= 0xFE00 and <= 0xFE0F
                         or 0x200D or 0x20E3;
            if (strip) { changed = true; continue; }
            builder.Append(rune.ToString());
        }
        return changed ? builder.ToString().Trim() : text;
    }

    public static bool HasKey(string key) =>
        Strings.TryGetValue(_language, out var lang) && lang.ContainsKey(key);
}

/// <summary>Textos propios de la beta macOS que no existen en el diccionario de Windows.</summary>
public static class MacLoc
{
    public static string Get(string language, string key) => language switch
    {
        "EN" => English.GetValueOrDefault(key) ?? Spanish.GetValueOrDefault(key) ?? key,
        "PT" => Portuguese.GetValueOrDefault(key) ?? Spanish.GetValueOrDefault(key) ?? key,
        _ => Spanish.GetValueOrDefault(key) ?? key
    };

    public static string L(string key) => MacLoc.Get(Loc.Language, key);

    private static readonly Dictionary<string, string> Spanish = new()
    {
        ["Beta_Title"] = "OMEGASOLVER BETA PRIVADA",
        ["Beta_Sub"] = "Acceso restringido a testers autorizados",
        ["Beta_KeyLabel"] = "Clave de acceso",
        ["Beta_Enter"] = "Entrar",
        ["Beta_WrongKey"] = "Clave incorrecta. Comprueba el acceso con el desarrollador.",
        ["Beta_Expired"] = "Esta beta expiro. Pide una nueva compilación al desarrollador.",
        ["Beta_Welcome"] = "Acceso concedido. Bienvenido/a a la beta de macOS.",
        ["Beta_DaysLeft"] = "Quedan {0} días de beta",
        ["Beta_Export"] = "Exportar Reporte Beta",
        ["Beta_Exported"] = "Reporte guardado en: {0}",
        ["Badge"] = "OMEGASOLVER v5.1.0-BETA [PRIVATE MACOS BUILD]",
        ["Mode_Basic"] = "Modo Básico",
        ["Mode_Advanced"] = "Modo Avanzado",
        ["Mode_BasicHint"] = "Acciones seguras y claras para cualquier usuario",
        ["Mode_AdvancedHint"] = "Diagnóstico profundo, red, energía y gestor de apps",
        ["Sec_Clean"] = "Limpieza",
        ["Sec_Diag"] = "Diagnóstico y reparación",
        ["Sec_Net"] = "Red y compartición",
        ["Sec_Apps"] = "Apps y paquetes",
        ["Sec_Sys"] = "Sistema",
        ["Act_AllInOne"] = "Limpieza Todo en 1-Clic",
        ["Act_AllInOne_D"] = "Cachés, logs, papelera, DNS y purga de memoria, con vista previa antes de aplicar.",
        ["Act_Caches"] = "Limpiar cachés",
        ["Act_Caches_D"] = "~/Library/Caches, /Library/Caches y cachés de navegadores",
        ["Act_Trash"] = "Vaciar Papelera",
        ["Act_Trash_D"] = "Papelera de la cuenta (~/.Trash), con vista previa y recuento de borrados",
        ["Cleanup_Preview"] = "Vista previa de limpieza",
        ["Cleanup_Scanning"] = "Buscando archivos para la vista previa…",
        ["Cleanup_PreviewFailed"] = "No se pudo preparar la vista previa. No se borró nada.",
        ["Cleanup_Cancelled"] = "Limpieza cancelada. No se borró nada.",
        ["Cleanup_Intro"] = "Revisa el alcance antes de aplicar. Aún no se ha borrado nada.",
        ["Cleanup_Local"] = "Archivos locales detectados",
        ["Cleanup_Candidates"] = "Archivos candidatos: {0:N0} · Tamaño estimado: {1} · Carpetas: {2:N0}",
        ["Cleanup_Exceptions"] = "Entradas excluidas: {0:N0} · Errores de acceso u operación: {1:N0}",
        ["Cleanup_Unestimated"] = "Fuera de la estimación",
        ["Cleanup_SystemCaches"] = "Cachés del sistema",
        ["Cleanup_SystemLogs"] = "Logs del sistema (.log y .gz de más de 7 días)",
        ["Cleanup_Elevated"] = "Requiere permiso de administrador si existe; se vuelve a comprobar al aplicar.",
        ["Cleanup_OtherSteps"] = "También se vacía DNS y se purga la memoria. Algunos pasos requieren permiso de administrador.",
        ["Cleanup_Excluded"] = "No se cuentan destinos no detectados, entradas inaccesibles, enlaces simbólicos ni rutas excluidas por las reglas de limpieza.",
        ["Cleanup_TrashScope"] = "Solo ~/.Trash de esta cuenta. No se incluye la Papelera de otros volúmenes.",
        ["Cleanup_TrashIncomplete"] = "No se vació por completo la Papelera.",
        ["Cleanup_Warning"] = "Al aplicar solo se seleccionan candidatos locales de esta vista previa. Se vuelven a comprobar, pero no se impiden cambios simultáneos durante el borrado. Solo se retiran carpetas vacías. El borrado es irreversible.",
        ["Cleanup_OutsidePreview"] = "Entradas locales conservadas por ser nuevas, haber cambiado o no estar en la vista previa: {0:N0}. Genera una nueva vista previa para limpiarlas.",
        ["Cleanup_UnsafeRoot"] = "Se omitió el destino porque su ruta local no es segura (por ejemplo, contiene un enlace simbólico).",
        ["Cleanup_Cancel"] = "Cancelar",
        ["Cleanup_Apply"] = "Aplicar limpieza",
        ["Act_Logs"] = "Limpiar logs",
        ["Act_Logs_D"] = "~/Library/Logs y /private/var/log (antiguos)",
        ["Act_Purge"] = "Purgar memoria (purge)",
        ["Act_Purge_D"] = "Libera memoria inactiva del disco de caché, como ipconfig en Windows",
        ["Act_Dns"] = "Reiniciar red y DNS",
        ["Act_Dns_D"] = "Flush de caché DNS y reinicio del stack de red",
        ["Act_Verify"] = "Verificar disco (SFC/DISK)",
        ["Act_Verify_D"] = "diskutil verifyVolume sobre el volumen principal",
        ["Act_Repair"] = "Reparar volumen (CHKDSK)",
        ["Act_Repair_D"] = "diskutil repairVolume en volúmenes seguros (root solo verifica)",
        ["Act_SysInfo"] = "Salud del sistema",
        ["Act_SysInfo_D"] = "macOS, hardware, S.M.A.R.T. y snapshots de Time Machine",
        ["Act_Processes"] = "Monitor de procesos",
        ["Act_Processes_D"] = "Todos los procesos con CPU/RAM reales, como el Administrador de tareas",
        ["Act_Mem"] = "Estado de memoria",
        ["Act_Mem_D"] = "Activa, inactiva, wired y comprimida vía vm_stat",
        ["Act_Brew"] = "Gestor de apps (Homebrew)",
        ["Act_Brew_D"] = "Buscar, instalar y actualizar apps; asistente si brew no está",
        ["Act_Share"] = "Compartir archivos por red",
        ["Act_Share_D"] = "Transferencia rsync / SMB a otro equipo o móvil (FTP)",
        ["Act_Energy"] = "Energía (pmset)",
        ["Act_Energy_D"] = "Consulta y ajustes reversibles de energía del Mac",
        ["Act_Mdm"] = "Perfil del Mac (MDM)",
        ["Act_Mdm_D"] = "Detecta gestión corporativa y protege las acciones agresivas",
        ["Act_Backups"] = "Cambios reversibles",
        ["Act_Backups_D"] = "Todo lo que la beta modifica queda respaldado y se revierte con 1 clic",
        ["St_LowMode"] = "Low Mode (menos brillo y bordes, ahorra CPU/RAM)",
        ["St_Theme"] = "Tema",
        ["St_Lang"] = "Idioma",
        ["Confirm_Risky"] = "Confirmar antes de operaciones peligrosas",
        ["Run_Action"] = "Ejecutar",
        ["Run_Ok"] = "Completado",
        ["Run_Fail"] = "Falló (código {0})",
        ["Run_Cancel"] = "Cancelar",
        ["Run_Close"] = "Cerrar",
        ["Free"] = "Libre",
        ["Beta_Cleanup_Report"] = "Reporte de limpieza: {0} archivos, {1} liberados",
        ["Beta_Revert_Ok"] = "Cambios revertidos correctamente",
        ["Beta_Revert_Empty"] = "No hay cambios que revertir",
        ["Beta_Enterprise_Warn"] = "Este Mac está gestionado por MDM/empresa: acciones agresivas bloqueadas.",
        ["Beta_Ssd_Protected"] = "Almacenamiento SSD detectado: desfragmentación bloqueada automáticamente (no existe en macOS, protección activa).",
        ["Brew_NotFound"] = "Homebrew no está instalado. ¿Abrir el asistente de instalación?",
        ["Brew_Install_Guide"] = "El asistente copiará el comando oficial de brew.sh, lo ejecutará y esperará a que termine."
    };

    private static readonly Dictionary<string, string> English = new()
    {
        ["Beta_Title"] = "OMEGASOLVER PRIVATE BETA",
        ["Beta_Sub"] = "Restricted access for authorized testers",
        ["Beta_KeyLabel"] = "Access key",
        ["Beta_Enter"] = "Enter",
        ["Beta_WrongKey"] = "Wrong key. Ask the developer for access.",
        ["Beta_Expired"] = "This beta has expired. Ask the developer for a new build.",
        ["Beta_Welcome"] = "Access granted. Welcome to the macOS beta.",
        ["Beta_DaysLeft"] = "{0} days of beta left",
        ["Beta_Export"] = "Export Beta Report",
        ["Beta_Exported"] = "Report saved at: {0}",
        ["Badge"] = "OMEGASOLVER v5.1.0-BETA [PRIVATE MACOS BUILD]",
        ["Mode_Basic"] = "Basic Mode",
        ["Mode_Advanced"] = "Advanced Mode",
        ["Mode_BasicHint"] = "Safe, clear actions for every user",
        ["Mode_AdvancedHint"] = "Deep diagnostics, network, power and app manager",
        ["Sec_Clean"] = "Cleanup",
        ["Sec_Diag"] = "Diagnostics & repair",
        ["Sec_Net"] = "Network & sharing",
        ["Sec_Apps"] = "Apps & packages",
        ["Sec_Sys"] = "System",
        ["Act_AllInOne"] = "All-in-1-Click Cleanup",
        ["Act_AllInOne_D"] = "Caches, logs, Trash, DNS and memory purge, with a preview before applying.",
        ["Act_Caches"] = "Clean caches",
        ["Act_Caches_D"] = "~/Library/Caches, /Library/Caches and browser caches",
        ["Act_Trash"] = "Empty Trash",
        ["Act_Trash_D"] = "Account Trash (~/.Trash), with a preview and deletion count",
        ["Cleanup_Preview"] = "Cleanup preview",
        ["Cleanup_Scanning"] = "Finding files for the cleanup preview…",
        ["Cleanup_PreviewFailed"] = "Could not prepare the preview. Nothing was deleted.",
        ["Cleanup_Cancelled"] = "Cleanup canceled. Nothing was deleted.",
        ["Cleanup_Intro"] = "Review the scope before applying. Nothing has been deleted yet.",
        ["Cleanup_Local"] = "Local files found",
        ["Cleanup_Candidates"] = "Candidate files: {0:N0} · Estimated size: {1} · Folders: {2:N0}",
        ["Cleanup_Exceptions"] = "Excluded entries: {0:N0} · Access or operation errors: {1:N0}",
        ["Cleanup_Unestimated"] = "Not included in the estimate",
        ["Cleanup_SystemCaches"] = "System caches",
        ["Cleanup_SystemLogs"] = "System logs (.log and .gz older than 7 days)",
        ["Cleanup_Elevated"] = "Requires administrator permission if present; checked again when you apply.",
        ["Cleanup_OtherSteps"] = "Also flushes DNS and purges memory. Some steps require administrator permission.",
        ["Cleanup_Excluded"] = "Undetected locations, inaccessible entries, symbolic links and paths excluded by cleanup rules are not counted.",
        ["Cleanup_TrashScope"] = "Only this account’s ~/.Trash. Trash on other volumes is not included.",
        ["Cleanup_TrashIncomplete"] = "Could not empty Trash completely.",
        ["Cleanup_Warning"] = "Applying selects only local candidates from this preview. Safety checks cannot prevent concurrent changes during deletion. Only empty folders are removed. Deletions cannot be undone.",
        ["Cleanup_OutsidePreview"] = "Local entries kept because they are new, changed, or were not in the preview: {0:N0}. Open a new preview to clean them.",
        ["Cleanup_UnsafeRoot"] = "This location was skipped because its local path is unsafe (for example, it contains a symbolic link).",
        ["Cleanup_Cancel"] = "Cancel",
        ["Cleanup_Apply"] = "Apply cleanup",
        ["Act_Logs"] = "Clean logs",
        ["Act_Logs_D"] = "~/Library/Logs and old /private/var/log files",
        ["Act_Purge"] = "Purge memory (purge)",
        ["Act_Purge_D"] = "Frees inactive disk-cache memory",
        ["Act_Dns"] = "Reset network & DNS",
        ["Act_Dns_D"] = "DNS cache flush and network stack restart",
        ["Act_Verify"] = "Verify disk",
        ["Act_Verify_D"] = "diskutil verifyVolume on the main volume",
        ["Act_Repair"] = "Repair volume",
        ["Act_Repair_D"] = "diskutil repairVolume on safe volumes (root only verifies)",
        ["Act_SysInfo"] = "System health",
        ["Act_SysInfo_D"] = "macOS, hardware, S.M.A.R.T. and Time Machine snapshots",
        ["Act_Processes"] = "Process monitor",
        ["Act_Processes_D"] = "Every process with real CPU/RAM usage",
        ["Act_Mem"] = "Memory status",
        ["Act_Mem_D"] = "Active, inactive, wired and compressed via vm_stat",
        ["Act_Brew"] = "App manager (Homebrew)",
        ["Act_Brew_D"] = "Search, install and update apps; assistant if brew is missing",
        ["Act_Share"] = "Share files over network",
        ["Act_Share_D"] = "rsync / SMB transfer to another computer or phone (FTP)",
        ["Act_Energy"] = "Power (pmset)",
        ["Act_Energy_D"] = "Reversible power settings for the Mac",
        ["Act_Mdm"] = "Mac profile (MDM)",
        ["Act_Mdm_D"] = "Detects corporate management and guards aggressive actions",
        ["Act_Backups"] = "Reversible changes",
        ["Act_Backups_D"] = "Everything the beta modifies is backed up and reverted in 1 click",
        ["St_LowMode"] = "Low Mode (less glow and thick borders, saves CPU/RAM)",
        ["St_Theme"] = "Theme",
        ["St_Lang"] = "Language",
        ["Confirm_Risky"] = "Confirm before risky operations",
        ["Run_Action"] = "Run",
        ["Run_Ok"] = "Completed",
        ["Run_Fail"] = "Failed (code {0})",
        ["Run_Cancel"] = "Cancel",
        ["Run_Close"] = "Close",
        ["Free"] = "Free",
        ["Beta_Cleanup_Report"] = "Cleanup report: {0} files, {1} freed",
        ["Beta_Revert_Ok"] = "Changes reverted successfully",
        ["Beta_Revert_Empty"] = "Nothing to revert",
        ["Beta_Enterprise_Warn"] = "This Mac is managed by MDM/enterprise: aggressive actions are blocked.",
        ["Beta_Ssd_Protected"] = "SSD storage detected: defragmentation is blocked automatically (it does not exist on macOS, protection active).",
        ["Brew_NotFound"] = "Homebrew is not installed. Open the install assistant?",
        ["Brew_Install_Guide"] = "The assistant will run the official brew.sh command and wait for it to finish."
    };

    private static readonly Dictionary<string, string> Portuguese = new()
    {
        ["Beta_Title"] = "OMEGASOLVER BETA PRIVADA",
        ["Beta_Sub"] = "Acesso restrito a testadores autorizados",
        ["Beta_KeyLabel"] = "Chave de acesso",
        ["Beta_Enter"] = "Entrar",
        ["Beta_WrongKey"] = "Chave incorreta. Solicite acesso ao desenvolvedor.",
        ["Beta_Expired"] = "Esta beta expirou. Solicite uma nova compilação ao desenvolvedor.",
        ["Beta_Welcome"] = "Acesso concedido. Bem-vindo à beta de macOS.",
        ["Beta_DaysLeft"] = "Restam {0} dias de beta",
        ["Beta_Export"] = "Exportar Relatório Beta",
        ["Beta_Exported"] = "Relatório salvo em: {0}",
        ["Badge"] = "OMEGASOLVER v5.1.0-BETA [PRIVATE MACOS BUILD]",
        ["Mode_Basic"] = "Modo Básico",
        ["Mode_Advanced"] = "Modo Avançado",
        ["Mode_BasicHint"] = "Ações seguras e claras para qualquer usuário",
        ["Mode_AdvancedHint"] = "Diagnóstico profundo, rede, energia e gerenciador de apps",
        ["Sec_Clean"] = "Limpeza",
        ["Sec_Diag"] = "Diagnóstico e reparo",
        ["Sec_Net"] = "Rede e compartilhamento",
        ["Sec_Apps"] = "Apps e pacotes",
        ["Sec_Sys"] = "Sistema",
        ["Act_AllInOne"] = "Limpeza Tudo em 1-Clique",
        ["Act_AllInOne_D"] = "Caches, logs, Lixeira, DNS e purga de memória, com prévia antes de aplicar.",
        ["Act_Caches"] = "Limpar caches",
        ["Act_Caches_D"] = "~/Library/Caches, /Library/Caches e caches de navegadores",
        ["Act_Trash"] = "Esvaziar Lixeira",
        ["Act_Trash_D"] = "Lixeira da conta (~/.Trash), com prévia e contagem de exclusões",
        ["Cleanup_Preview"] = "Prévia da limpeza",
        ["Cleanup_Scanning"] = "Buscando arquivos para a prévia da limpeza…",
        ["Cleanup_PreviewFailed"] = "Não foi possível preparar a prévia. Nada foi excluído.",
        ["Cleanup_Cancelled"] = "Limpeza cancelada. Nada foi excluído.",
        ["Cleanup_Intro"] = "Revise o escopo antes de aplicar. Nada foi excluído ainda.",
        ["Cleanup_Local"] = "Arquivos locais encontrados",
        ["Cleanup_Candidates"] = "Arquivos candidatos: {0:N0} · Tamanho estimado: {1} · Pastas: {2:N0}",
        ["Cleanup_Exceptions"] = "Itens excluídos da limpeza: {0:N0} · Erros de acesso ou operação: {1:N0}",
        ["Cleanup_Unestimated"] = "Fora da estimativa",
        ["Cleanup_SystemCaches"] = "Caches do sistema",
        ["Cleanup_SystemLogs"] = "Logs do sistema (.log e .gz com mais de 7 dias)",
        ["Cleanup_Elevated"] = "Requer permissão de administrador se existir; verificado novamente ao aplicar.",
        ["Cleanup_OtherSteps"] = "Também esvazia o cache DNS e faz a purga de memória. Algumas etapas exigem permissão de administrador.",
        ["Cleanup_Excluded"] = "Locais não detectados, itens inacessíveis, links simbólicos e caminhos excluídos pelas regras da limpeza não entram na contagem.",
        ["Cleanup_TrashScope"] = "Somente ~/.Trash desta conta. A Lixeira de outros volumes não está incluída.",
        ["Cleanup_TrashIncomplete"] = "Não foi possível esvaziar completamente a Lixeira.",
        ["Cleanup_Warning"] = "Ao aplicar, só são selecionados candidatos locais desta prévia. As verificações não impedem alterações simultâneas durante a exclusão. Só pastas vazias são removidas. As exclusões são irreversíveis.",
        ["Cleanup_OutsidePreview"] = "Itens locais mantidos por serem novos, terem mudado ou não estarem na prévia: {0:N0}. Abra uma nova prévia para limpá-los.",
        ["Cleanup_UnsafeRoot"] = "O destino foi ignorado porque o caminho local não é seguro (por exemplo, contém um link simbólico).",
        ["Cleanup_Cancel"] = "Cancelar",
        ["Cleanup_Apply"] = "Aplicar limpeza",
        ["Act_Logs"] = "Limpar logs",
        ["Act_Logs_D"] = "~/Library/Logs e /private/var/log (antigos)",
        ["Act_Purge"] = "Purgar memória (purge)",
        ["Act_Purge_D"] = "Libera memória inativa do cache de disco",
        ["Act_Dns"] = "Reiniciar rede e DNS",
        ["Act_Dns_D"] = "Flush do cache DNS e reinício da pilha de rede",
        ["Act_Verify"] = "Verificar disco",
        ["Act_Verify_D"] = "diskutil verifyVolume no volume principal",
        ["Act_Repair"] = "Reparar volume",
        ["Act_Repair_D"] = "diskutil repairVolume em volumes seguros (root só verifica)",
        ["Act_SysInfo"] = "Saúde do sistema",
        ["Act_SysInfo_D"] = "macOS, hardware, S.M.A.R.T. e snapshots do Time Machine",
        ["Act_Processes"] = "Monitor de processos",
        ["Act_Processes_D"] = "Todos os processos com CPU/RAM reais",
        ["Act_Mem"] = "Estado da memória",
        ["Act_Mem_D"] = "Ativa, inativa, wired e comprimida via vm_stat",
        ["Act_Brew"] = "Gerenciador de apps (Homebrew)",
        ["Act_Brew_D"] = "Buscar, instalar e atualizar apps; assistente se brew não estiver",
        ["Act_Share"] = "Compartilhar arquivos pela rede",
        ["Act_Share_D"] = "Transferência rsync / SMB para outro computador ou celular (FTP)",
        ["Act_Energy"] = "Energia (pmset)",
        ["Act_Energy_D"] = "Ajustes de energia reversíveis do Mac",
        ["Act_Mdm"] = "Perfil do Mac (MDM)",
        ["Act_Mdm_D"] = "Detecta gerenciamento corporativo e protege ações agressivas",
        ["Act_Backups"] = "Mudanças reversíveis",
        ["Act_Backups_D"] = "Tudo o que a beta modifica fica com backup e reverte com 1 clique",
        ["St_LowMode"] = "Low Mode (menos brilho e bordas grossas, economiza CPU/RAM)",
        ["St_Theme"] = "Tema",
        ["St_Lang"] = "Idioma",
        ["Confirm_Risky"] = "Confirmar antes de operações perigosas",
        ["Run_Action"] = "Executar",
        ["Run_Ok"] = "Concluído",
        ["Run_Fail"] = "Falhou (código {0})",
        ["Run_Cancel"] = "Cancelar",
        ["Run_Close"] = "Fechar",
        ["Free"] = "Livre",
        ["Beta_Cleanup_Report"] = "Relatório de limpeza: {0} arquivos, {1} liberados",
        ["Beta_Revert_Ok"] = "Mudanças revertidas com sucesso",
        ["Beta_Revert_Empty"] = "Nada para reverter",
        ["Beta_Enterprise_Warn"] = "Este Mac é gerenciado por MDM/empresa: ações agressivas bloqueadas.",
        ["Beta_Ssd_Protected"] = "Armazenamento SSD detectado: desfragmentação bloqueada automaticamente (não existe no macOS, proteção ativa).",
        ["Brew_NotFound"] = "O Homebrew não está instalado. Abrir o assistente de instalação?",
        ["Brew_Install_Guide"] = "O assistente executará o comando oficial do brew.sh e aguardará o término."
    };
}
