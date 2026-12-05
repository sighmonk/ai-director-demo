using System;
using System.IO;
using System.Text.Json;

/// <summary>
/// One JSONL file per experiment session. The LLM policy writes its decision records into the same
/// file; both writers run on the main thread, so appends stay ordered without a shared lock.
/// </summary>
public sealed class ExperimentTelemetry
{
    private readonly object _gate = new();

    public ExperimentTelemetry(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A telemetry path is required.", nameof(path));
        Path = path;
    }

    public string Path { get; }

    /// <summary>Truncates the file so an interrupted session never mixes two runs.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            string? directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(Path, string.Empty);
        }
    }

    public void Append(object record)
    {
        string line = JsonSerializer.Serialize(record);
        lock (_gate)
        {
            File.AppendAllText(Path, line + "\n");
        }
    }
}
