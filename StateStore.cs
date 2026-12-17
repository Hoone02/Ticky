using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TodoList;

/// <summary>
/// Reads and writes state.json for both the app window and the MCP server (Ticky.exe --mcp).
/// Every read-modify-write runs under a named mutex, and writes go through a temp file + rename,
/// so the two processes never see a half-written file or overwrite each other's changes.
/// </summary>
public static class StateStore
{
    public const string DefaultProjectName = "\uAE30\uBCF8";

    public static readonly string DataDirectory =
        Environment.GetEnvironmentVariable("TICKY_DATA_DIR") is { Length: > 0 } overrideDirectory
            ? overrideDirectory
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TodoListLight");

    public static readonly string StatePath = Path.Combine(DataDirectory, "state.json");

    private static readonly string MutexName = $@"Local\Ticky.State.{Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(StatePath.ToLowerInvariant())))[..16]}";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static T WithLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, MutexName);
        var hasLock = false;
        try
        {
            try
            {
                hasLock = mutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                hasLock = true;
            }

            return action();
        }
        finally
        {
            if (hasLock)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    public static void WithLock(Action action)
    {
        WithLock(() =>
        {
            action();
            return true;
        });
    }

    public static string? ReadText()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.Exists(StatePath) ? File.ReadAllText(StatePath) : null;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(50);
            }
        }
    }

    public static void WriteText(string json)
    {
        Directory.CreateDirectory(DataDirectory);
        var tempPath = StatePath + ".tmp";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, StatePath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(50);
            }
        }
    }

    public static AppState Parse(string? json, out bool changed)
    {
        AppState state;
        try
        {
            state = string.IsNullOrWhiteSpace(json)
                ? new AppState()
                : JsonSerializer.Deserialize<AppState>(json) ?? new AppState();
        }
        catch (JsonException)
        {
            state = new AppState();
        }

        changed = Normalize(state);
        return state;
    }

    public static string Serialize(AppState state)
    {
        Normalize(state);
        return JsonSerializer.Serialize(state, SerializerOptions);
    }

    /// <summary>Migrates the legacy single list and fills in missing ids. Returns true if anything changed.</summary>
    public static bool Normalize(AppState state)
    {
        var changed = false;
        state.Projects ??= [];

        if (state.Projects.Count == 0)
        {
            state.Projects.Add(new TodoProject
            {
                Name = DefaultProjectName,
                Items = new(state.Items ?? [])
            });
            changed = true;
        }

        if (state.Items is not null)
        {
            state.Items = null;
            changed = true;
        }

        foreach (var project in state.Projects)
        {
            if (string.IsNullOrWhiteSpace(project.Id))
            {
                project.Id = NewId();
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(project.Name))
            {
                project.Name = DefaultProjectName;
                changed = true;
            }

            foreach (var item in project.Items)
            {
                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    item.Id = NewId();
                    changed = true;
                }
            }
        }

        if (state.Projects.All(project => project.Id != state.SelectedProjectId))
        {
            state.SelectedProjectId = state.Projects[0].Id;
            changed = true;
        }

        return changed;
    }

    public static string NewId()
    {
        return Guid.NewGuid().ToString("N")[..8];
    }
}
