namespace CerebraStill.Data;

/// <summary>
/// Runtime-computed location of the app's single SQLite database. Never hard-coded in source:
/// one workspace directory inside the per-user application data root, resolved at run time (persistence.md philosophy + issue "do not hard-code a global database location").
/// </summary>
public static class CerebraStillWorkspace
{
    public const string DatabaseFileName = "cerebrastill.db";
    public const string SettingsFileName = "llm-settings.json";
    public const string PromptsFileName = "prompts.json";

    /// <summary>The workspace directory that contains the SQLite file.</summary>
    public static string WorkspaceDirectory => System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData) + "/CerebraStill";

    /// <summary>Full path of the SQLite database file (parent directories are created on first use).</summary>
    public static string DatabasePath
    {
        get
        {
            System.IO.Directory.CreateDirectory(WorkspaceDirectory);
            return WorkspaceDirectory + "/" + DatabaseFileName;
        }
    }
    /// <summary>Full path of the LLM settings file (parent directories are created on first use).</summary>
    public static string SettingsPath
    {
        get
        {
            System.IO.Directory.CreateDirectory(WorkspaceDirectory);
            return WorkspaceDirectory + "/" + SettingsFileName;
        }
    }
    /// <summary>Full path of the per-run log folder (created next to the database on first use).</summary>
    public static string LogsDirectory
    {
        get
        {
            System.IO.Directory.CreateDirectory(WorkspaceDirectory);
            var logs = WorkspaceDirectory + "/logs";
            System.IO.Directory.CreateDirectory(logs);
            return logs;
        }
    }
    /// <summary>Full path of the user prompt-override file (parent directories are created on first use).</summary>
    public static string PromptsPath
    {
        get
        {
            System.IO.Directory.CreateDirectory(WorkspaceDirectory);
            return WorkspaceDirectory + "/" + PromptsFileName;
        }
    }
}
