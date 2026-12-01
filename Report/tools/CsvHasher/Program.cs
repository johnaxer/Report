using System.Text;
using System.Diagnostics;
using Microsoft.AspNetCore.Identity;

Console.OutputEncoding = new UTF8Encoding(false);
if (args.Length == 0 || (args.Length == 1 && args[0] is "--help" or "-h"))
{
    PrintUsage();
    return 0;
}
if (args.Length != 2 || args.Any(string.IsNullOrWhiteSpace))
{
    PrintUsage();
    return 1;
}

string? temporary = null;
try
{
    var source = Path.GetFullPath(args[0]);
    if (!File.Exists(source)) throw new InvalidDataException("CSV file does not exist.");
    if (!string.Equals(Path.GetExtension(source), ".csv", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Input file must have a .csv extension.");
    var output = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + ".hashed.csv");
    if (File.Exists(output) || Directory.Exists(output))
        throw new InvalidDataException("Output already exists. Move or rename it before trying again.");

    using var progress = new ConversionProgress();
    progress.Phase("Reading CSV...");
    var bytes = File.ReadAllBytes(source);
    if (bytes.Length < 3 || bytes[0] != 0xEF || bytes[1] != 0xBB || bytes[2] != 0xBF)
        throw new InvalidDataException("CSV must use UTF-8 with BOM encoding.");
    progress.Phase("Parsing and validating CSV...");
    var records = Csv.Read(new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3));
    if (records.Count == 0) throw new InvalidDataException("CSV header is missing.");
    var headers = records[0];
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var header in headers)
        if (string.IsNullOrWhiteSpace(header) || !names.Add(header))
            throw new InvalidDataException("CSV headers must be nonblank and unique (case-insensitive).");
    if (names.Contains("hash_txt")) throw new InvalidDataException("CSV already contains a hash_txt column.");
    var column = headers.FindIndex(name => string.Equals(name, args[1], StringComparison.OrdinalIgnoreCase));
    if (column < 0) throw new InvalidDataException("Specified column does not exist.");
    for (var row = 1; row < records.Count; row++)
        if (records[row].Count != headers.Count)
            throw new InvalidDataException($"Data row {row} has an incorrect number of fields.");

    // Write beside the destination, then rename only after the entire conversion succeeds.
    temporary = Path.Combine(Path.GetDirectoryName(source)!, $".csvhash-{Guid.NewGuid():N}.tmp");
    var skipped = new List<int>();
    var hasher = new PasswordHasher<string>();
    progress.StartHashing(records.Count - 1);
    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    using (var writer = new StreamWriter(stream, new UTF8Encoding(true)))
    {
        writer.NewLine = "\r\n";
        Csv.Write(writer, headers.Append("hash_txt"));
        for (var row = 1; row < records.Count; row++)
        {
            var password = records[row][column];
            var hash = "";
            if (string.IsNullOrWhiteSpace(password)) skipped.Add(row);
            else
            {
                // The built-in PasswordHasher does not bind the hash to a user ID.
                hash = hasher.HashPassword(string.Empty, password);
                if (hasher.VerifyHashedPassword(string.Empty, hash, password) == PasswordVerificationResult.Failed)
                    throw new InvalidDataException($"Hash verification failed at data row {row}.");
            }
            Csv.Write(writer, records[row].Append(hash));
            progress.Report(row, skipped.Count);
        }
        progress.Phase("Finalizing output...");
    }
    File.Move(temporary, output, overwrite: false);
    temporary = null;
    progress.Complete(records.Count - 1, skipped.Count);
    Console.WriteLine($"Output: {output}");
    Console.WriteLine($"Hashed: {records.Count - 1 - skipped.Count}; skipped: {skipped.Count}");
    if (skipped.Count > 0) Console.WriteLine($"Skipped data rows (header excluded): {string.Join(", ", skipped)}");
    return 0;
}
catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException or IOException or UnauthorizedAccessException or ArgumentException)
{
    // Do not print input records, passwords, hashes, or parser exception details.
    Console.Error.WriteLine("Error: " + (ex is InvalidDataException ? ex.Message :
        ex is DecoderFallbackException ? "CSV contains invalid UTF-8 data." : "Could not read or write the CSV. Check the path, permissions and file locks."));
    return 1;
}
finally
{
    if (temporary is not null)
    {
        try { File.Delete(temporary); }
        catch (IOException) { Console.Error.WriteLine("Error: Could not remove the temporary output file."); }
        catch (UnauthorizedAccessException) { Console.Error.WriteLine("Error: Could not remove the temporary output file."); }
    }
}

static void PrintUsage()
{
    Console.WriteLine("Usage: CsvHasher.exe <csv-file> <column-name>");
    Console.WriteLine("Example: CsvHasher.exe accounts.csv Password");
    Console.WriteLine("Input: UTF-8 BOM, comma-separated CSV. Output: <name>.hashed.csv");
}

internal sealed class ConversionProgress : IDisposable
{
    private readonly Stopwatch total = Stopwatch.StartNew();
    private readonly Stopwatch hashing = new();
    private readonly bool interactive = !Console.IsErrorRedirected;
    private TimeSpan lastUpdate;
    private int count;
    private int lineLength;

    public void Phase(string message)
    {
        EndLine();
        Console.Error.WriteLine(message);
    }

    public void StartHashing(int count)
    {
        this.count = count;
        hashing.Start();
        Phase($"Hashing {count} data rows (header excluded)...");
        Report(0, 0, force: true);
    }

    public void Report(int processed, int skipped, bool force = false)
    {
        var elapsed = hashing.Elapsed;
        if (!force && elapsed - lastUpdate < TimeSpan.FromMilliseconds(750)) return;
        lastUpdate = elapsed;
        // Reserve 100% for the successful close and rename of the output file.
        var percent = count == 0 ? 0 : Math.Min(99.9, processed * 100.0 / count);
        var rate = elapsed.TotalSeconds > 0 ? processed / elapsed.TotalSeconds : 0;
        var remaining = rate > 0 ? FormatTime(TimeSpan.FromSeconds((count - processed) / rate)) : "estimating...";
        var message = FormattableString.Invariant(
            $"Progress: {percent:F1}% | {processed}/{count} | hashed: {processed - skipped} | skipped: {skipped} | elapsed: {FormatTime(total.Elapsed)} | {rate:F1} rows/s | ETA: {remaining}");
        if (interactive)
        {
            Console.Error.Write("\r" + message.PadRight(lineLength));
            lineLength = message.Length;
        }
        else Console.Error.WriteLine(message);
    }

    public void Complete(int processed, int skipped) =>
        Phase($"Completed: 100% | {processed}/{count} | hashed: {processed - skipped} | skipped: {skipped} | total elapsed: {FormatTime(total.Elapsed)}");

    private static string FormatTime(TimeSpan value) =>
        $"{(long)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}";

    private void EndLine()
    {
        if (lineLength == 0) return;
        Console.Error.WriteLine();
        lineLength = 0;
    }

    public void Dispose() => EndLine();
}

internal static class Csv
{
    // Strict comma-separated records; quoted fields may contain commas and CR/LF.
    public static List<List<string>> Read(string text)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var closed = false;
        var started = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else { quoted = false; closed = true; }
                }
                else field.Append(c);
                continue;
            }
            if (c == ',' || c is '\r' or '\n')
            {
                record.Add(field.ToString());
                field.Clear();
                closed = started = false;
                if (c != ',')
                {
                    records.Add(record);
                    record = new List<string>();
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                }
            }
            else if (closed || (c == '"' && started))
                throw new InvalidDataException($"Invalid CSV quoting at record {records.Count + 1} (including header).");
            else
            {
                if (c == '"') quoted = true;
                else field.Append(c);
                started = true;
            }
        }
        if (quoted) throw new InvalidDataException($"Unclosed CSV quote at record {records.Count + 1} (including header).");
        if (started || closed || record.Count > 0)
        {
            record.Add(field.ToString());
            records.Add(record);
        }
        return records;
    }

    public static void Write(TextWriter writer, IEnumerable<string> fields) =>
        writer.WriteLine(string.Join(",", fields.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")));
}
