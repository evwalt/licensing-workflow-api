using System.Globalization;
using System.Net.Mail;
using LicensingWorkflow.Api.Domain;
using Microsoft.VisualBasic.FileIO;

namespace LicensingWorkflow.Api.Import;

internal sealed class LegacyExport
{
    private static readonly string[] Columns =
    [
        "ROW_ID", "CREATED", "LAST_UPD", "CON_LAST_NAME", "CON_FST_NAME",
        "CON_EMAIL_ADDR", "X_CREDENTIAL_TYPE", "STATUS_CD", "X_SUBMIT_DT",
    ];

    private static readonly string[] DateFormats =
        ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "MM/dd/yyyy HH:mm:ss"];

    public List<(LicenseApplication Application, string OriginalLine)> Applications { get; } = [];
    public List<string> Rejects { get; } = [];

    public static LegacyExport Read(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var header = ReadFields(reader.ReadLine() ?? "");
        if (header is null || !header.SequenceEqual(Columns, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The CSV header must contain the nine legacy export columns in order.");

        var export = new LegacyExport();
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fields = ReadFields(line);
            var reason = Validate(fields, out var application);
            if (reason is null)
                export.Applications.Add((application!, line));
            else
                export.Rejects.Add(FormatReject(line, reason));
        }

        return export;
    }

    private static string[]? ReadFields(string line)
    {
        // Each physical line is a record so a broken quote cannot consume the following rows.
        using var parser = new TextFieldParser(new StringReader(line))
        {
            Delimiters = [","],
            HasFieldsEnclosedInQuotes = true,
        };
        try
        {
            return parser.ReadFields();
        }
        catch (MalformedLineException)
        {
            return null;
        }
    }

    private static string? Validate(string[]? fields, out LicenseApplication? application)
    {
        application = null;
        if (fields is null || fields.Length != Columns.Length)
            return "Expected nine CSV fields on one line.";

        for (var i = 0; i < fields.Length; i++)
        {
            if (fields[i].Length == 0)
                return $"{Columns[i]} is required.";
        }

        var name = $"{fields[4]} {fields[3]}";
        var email = fields[5];
        if (fields[0].Length > 64)
            return "ROW_ID exceeds 64 characters.";
        if (name.Length > 200)
            return "Applicant name exceeds 200 characters.";
        if (email.Length > 193 || !MailAddress.TryCreate(email, out var address) || address.Address != email)
            return "CON_EMAIL_ADDR must be an email address of at most 193 characters.";
        if (fields[6].Length > 100)
            return "X_CREDENTIAL_TYPE exceeds 100 characters.";

        var status = fields[7].ToUpperInvariant() switch
        {
            "PENDING" => ApplicationStatus.Submitted,
            "IN REVIEW" => ApplicationStatus.UnderReview,
            "APPROVED" => ApplicationStatus.Approved,
            "DENIED" => ApplicationStatus.Denied,
            _ => (ApplicationStatus?)null,
        };
        if (status is null)
            return "Unknown STATUS_CD.";
        if (!TryDate(fields[1], out var created))
            return "Invalid CREATED date.";
        if (!TryDate(fields[2], out var updated))
            return "Invalid LAST_UPD date.";
        if (!TryDate(fields[8], out var submitted))
            return "Invalid X_SUBMIT_DT date.";

        application = new LicenseApplication
        {
            LegacyId = fields[0],
            LegacyUpdatedAt = updated,
            ApplicantId = $"legacy:{email.ToLowerInvariant()}",
            ApplicantName = name,
            LicenseType = fields[6],
            Status = status.Value,
            CreatedAt = created,
            SubmittedAt = submitted,
        };
        return null;
    }

    private static bool TryDate(string value, out DateTimeOffset result) =>
        DateTimeOffset.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out result);

    public static string FormatReject(string line, string reason) => $"{Quote(line)},{Quote(reason)}";

    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}
