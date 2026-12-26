namespace iMobileDevice.Managed.Services;

using System.Text.Json;

/// <summary>
/// Parsed representation of an iOS crash report (<c>.ips</c> JSON-v2 format or legacy Apple text crash log).
/// </summary>
public sealed record IpsCrashReport(
    string? FileName,
    string? AppName,
    string? AppVersion,
    string? BundleIdentifier,
    string? BugType,
    string? Timestamp,
    string? OsVersion,
    int? Pid,
    string? ExceptionType,
    string? ExceptionSignal,
    string? ExceptionSubtype,
    string? TerminationReason,
    int? FaultingThread,
    bool IsJsonIps,
    string RawText)
{
    public string? IncidentId { get; init; }

    /// <summary>
    /// Parses either a modern iOS <c>.ips</c> report (JSON metadata line + JSON body) or a legacy key-value text crash log.
    /// </summary>
    public static IpsCrashReport Parse(string content, string? fileName = null)
    {
        ArgumentNullException.ThrowIfNull(content);

        string trimmed = content.TrimStart();
        if (trimmed.StartsWith('{'))
        {
            if (TryParseJsonIps(trimmed, fileName, content, out IpsCrashReport? ips))
            {
                return ips!;
            }
        }

        return ParseLegacyText(content, fileName);
    }

    internal static (string Header, string Body) SplitReport(string raw)
    {
        string text = raw.Trim();
        int newline = text.IndexOf('\n');
        if (newline > 0 && text.StartsWith('{') && text[..newline].TrimEnd().EndsWith('}'))
            return (text[..newline].TrimEnd(), text[(newline + 1)..].TrimStart());
        // A lone JSON object contains both metadata and the crash body.
        return (text, text);
    }

    private static bool TryParseJsonIps(string trimmed, string? fileName, string rawText, out IpsCrashReport? report)
    {
        report = null;
        var (headerJson, bodyJson) = SplitReport(trimmed);

        try
        {
            using JsonDocument headerDoc = JsonDocument.Parse(headerJson);
            JsonElement header = headerDoc.RootElement;
            if (header.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string? appName = GetString(header, "app_name") ?? GetString(header, "name");
            string? appVersion = GetString(header, "app_version");
            string? bundleId = GetString(header, "bundleID");
            string? bugType = GetString(header, "bug_type");
            string? timestamp = GetString(header, "timestamp");
            string? osVersion = GetString(header, "os_version");

            int? pid = null;
            string? exceptionType = null;
            string? exceptionSignal = null;
            string? exceptionSubtype = null;
            string? terminationReason = null;
            int? faultingThread = null;

            if (!string.IsNullOrEmpty(bodyJson) && bodyJson.StartsWith('{'))
            {
                try
                {
                    using JsonDocument bodyDoc = JsonDocument.Parse(bodyJson);
                    JsonElement body = bodyDoc.RootElement;
                    if (body.ValueKind == JsonValueKind.Object)
                    {
                        appName ??= GetString(body, "procName");
                        pid = GetInt32(body, "pid");
                        faultingThread = GetInt32(body, "faultingThread");

                        if (body.TryGetProperty("exception", out JsonElement exc) && exc.ValueKind == JsonValueKind.Object)
                        {
                            exceptionType = GetString(exc, "type");
                            exceptionSignal = GetString(exc, "signal");
                            exceptionSubtype = GetString(exc, "subtype");
                        }

                        if (body.TryGetProperty("termination", out JsonElement term) && term.ValueKind == JsonValueKind.Object)
                        {
                            terminationReason = GetString(term, "indicator") ?? GetString(term, "namespace");
                        }

                        if (bundleId is null && body.TryGetProperty("bundleInfo", out JsonElement bi) && bi.ValueKind == JsonValueKind.Object)
                        {
                            bundleId = GetString(bi, "CFBundleIdentifier");
                            appVersion ??= GetString(bi, "CFBundleShortVersionString");
                        }
                    }
                }
                catch (JsonException)
                {
                    // Header was valid JSON while body may be legacy/plain text (common in older .ips files).
                }
            }

            report = new IpsCrashReport(
                FileName: fileName,
                AppName: appName,
                AppVersion: appVersion,
                BundleIdentifier: bundleId,
                BugType: bugType,
                Timestamp: timestamp,
                OsVersion: osVersion,
                Pid: pid,
                ExceptionType: exceptionType,
                ExceptionSignal: exceptionSignal,
                ExceptionSubtype: exceptionSubtype,
                TerminationReason: terminationReason,
                FaultingThread: faultingThread,
                IsJsonIps: true,
                RawText: rawText) { IncidentId = GetString(header, "incident_id") };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static IpsCrashReport ParseLegacyText(string content, string? fileName)
    {
        string? incident = null;
        string? appName = null;
        string? appVersion = null;
        string? bundleId = null;
        string? timestamp = null;
        string? osVersion = null;
        int? pid = null;
        string? exceptionType = null;
        string? exceptionSubtype = null;
        string? terminationReason = null;
        int? faultingThread = null;

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            string key = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            if (value.Length == 0)
            {
                continue;
            }

            switch (key)
            {
                case "Incident Identifier": incident = value; break;
                case "Process":
                    int openBracket = value.IndexOf('[');
                    if (openBracket > 0)
                    {
                        appName = value[..openBracket].Trim();
                        int closeBracket = value.IndexOf(']', openBracket + 1);
                        if (closeBracket > openBracket + 1 &&
                            int.TryParse(value[(openBracket + 1)..closeBracket], out int parsedPid))
                        {
                            pid = parsedPid;
                        }
                    }
                    else
                    {
                        appName = value;
                    }
                    break;
                case "Identifier":
                    bundleId = value;
                    break;
                case "Version":
                    appVersion = value;
                    break;
                case "Date/Time":
                    timestamp = value;
                    break;
                case "OS Version":
                    osVersion = value;
                    break;
                case "Exception Type":
                    exceptionType = value;
                    break;
                case "Exception Subtype":
                    exceptionSubtype = value;
                    break;
                case "Termination Reason":
                    terminationReason = value;
                    break;
                case "Triggered by Thread":
                    if (int.TryParse(value, out int threadIdx))
                    {
                        faultingThread = threadIdx;
                    }
                    break;
            }
        }

        return new IpsCrashReport(
            FileName: fileName,
            AppName: appName,
            AppVersion: appVersion,
            BundleIdentifier: bundleId,
            BugType: null,
            Timestamp: timestamp,
            OsVersion: osVersion,
            Pid: pid,
            ExceptionType: exceptionType,
            ExceptionSignal: null,
            ExceptionSubtype: exceptionSubtype,
            TerminationReason: terminationReason,
            FaultingThread: faultingThread,
            IsJsonIps: false,
            RawText: content) { IncidentId = incident };
    }

    private static string? GetString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? GetInt32(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int num)
            ? num
            : null;
}
