using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RoghtiaSystem_JahidKawa.Server.Data;
using RoghtiaSystem_JahidKawa.Server.Data.Models;
using RoghtiaSystem_JahidKawa.Server.ViewModels;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RoghtiaSystem_JahidKawa.Server.Controllers;

[Authorize]
[ApiController]
[Route("api/data-backup")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DataBackupController(MainDbContext context) : ControllerBase
{
    private const int MaxFileSize = 20 * 1024 * 1024;
    private const string DefaultBackupPassword = "E-Roghtia-Backup-2026";
    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpPost("export")]
    public async Task<IActionResult> Export(CancellationToken cancellationToken)
    {
        var id = UserId;
        var treatments = await context.Treatments.AsNoTracking().Where(x => x.UserId == id).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var treatmentIds = treatments.Select(x => x.Id).ToHashSet();
        var data = new BackupDocument
        {
            Doctor = (await context.DoctorInformation.AsNoTracking().SingleOrDefaultAsync(x => x.LoggedInUserId == id, cancellationToken)) is { } doctor ? new DoctorBackup(doctor) : null,
            Medications = (await context.Medications.AsNoTracking().Where(x => x.UserId == id).ToListAsync(cancellationToken)).Select(MedicationBackup.From).ToList(),
            Patients = (await context.Patients.AsNoTracking().Where(x => x.UserId == id).ToListAsync(cancellationToken)).Select(PatientBackup.From).ToList(),
            ClinicalNotes = await context.ClinicalNotes.AsNoTracking().Where(x => x.UserId == id).Select(x => new TextBackup(x.Id, x.Text)).ToListAsync(cancellationToken),
            AdditionalInstructions = await context.AdditionalInstructions.AsNoTracking().Where(x => x.UserId == id).Select(x => new TextBackup(x.Id, x.Text)).ToListAsync(cancellationToken),
            Diagnostics = (await context.DiagnosticInvestigations.AsNoTracking().Where(x => x.UserId == id).ToListAsync(cancellationToken)).Select(DiagnosticBackup.From).ToList(),
            Templates = (await context.TreatmentTemplates.AsNoTracking().Where(x => x.UserId == id).ToListAsync(cancellationToken)).Select(TemplateBackup.From).ToList(),
            Treatments = treatments.Select(x => TreatmentBackup.From(x)).ToList(),
            Items = (await context.PrescriptionItems.AsNoTracking().Where(x => treatmentIds.Contains(x.TreatmentId)).ToListAsync(cancellationToken)).Select(ItemBackup.From).ToList(),
            TreatmentNotes = await context.TreatmentClinicalNotes.AsNoTracking().Where(x => treatmentIds.Contains(x.TreatmentId)).Select(x => new LinkBackup(x.TreatmentId, x.ClinicalNoteId)).ToListAsync(cancellationToken),
            TreatmentInstructions = await context.TreatmentAdditionalInstructions.AsNoTracking().Where(x => treatmentIds.Contains(x.TreatmentId)).Select(x => new LinkBackup(x.TreatmentId, x.AdditionalInstructionId)).ToListAsync(cancellationToken),
            TreatmentDiagnostics = await context.TreatmentDiagnosticInvestigations.AsNoTracking().Where(x => treatmentIds.Contains(x.TreatmentId)).Select(x => new LinkBackup(x.TreatmentId, x.DiagnosticInvestigationId)).ToListAsync(cancellationToken)
        };
        using var book = new XLWorkbook();
        var sheet = book.Worksheets.Add("E-Roghtia Backup");
        sheet.Cell("A1").Value = "E-Roghtia backup"; sheet.Cell("A2").Value = "Version"; sheet.Cell("B2").Value = 1;
        sheet.Cell("A3").Value = "Exported at (UTC)"; sheet.Cell("B3").Value = DateTime.UtcNow.ToString("O");
        var encrypted = Encrypt(JsonSerializer.Serialize(data), DefaultBackupPassword);
        var parts = encrypted.CipherText.Chunk(30000).Select(part => new string(part)).ToList();
        sheet.Cell("B2").Value = 2;
        sheet.Cell("A4").Value = "Data parts"; sheet.Cell("B4").Value = parts.Count;
        sheet.Cell("A5").Value = "Salt"; sheet.Cell("B5").Value = encrypted.Salt;
        sheet.Cell("A6").Value = "Nonce"; sheet.Cell("B6").Value = encrypted.Nonce;
        sheet.Cell("A7").Value = "Tag"; sheet.Cell("B7").Value = encrypted.Tag;
        for (var index = 0; index < parts.Count; index++) { sheet.Cell(9 + index, 1).Value = "Encrypted data"; sheet.Cell(9 + index, 2).Value = parts[index]; }
        sheet.Row(1).Style.Font.Bold = true; sheet.Column(1).Width = 22; sheet.Column(2).Width = 100;
        using var output = new MemoryStream(); book.SaveAs(output);
        return File(output.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"E-Roghtia-backup-{DateTime.UtcNow:yyyy-MM-dd}.xlsx");
    }

    [HttpPost("restore")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxFileSize)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxFileSize)]
    public async Task<IActionResult> Restore([FromForm] RestoreForm form, CancellationToken cancellationToken)
    {
        if (form.File == null || form.File.Length is < 1 or > MaxFileSize || !string.Equals(Path.GetExtension(form.File.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase)) return BadRequest(new AuthError("INVALID_BACKUP", "Choose a valid .xlsx backup file."));
        BackupDocument backup;
        try
        {
            await using var input = form.File.OpenReadStream(); using var book = new XLWorkbook(input);
            var sheet = book.Worksheet("E-Roghtia Backup");
            var version = sheet.Cell("B2").GetValue<int>();
            if (sheet.Cell("A1").GetString() != "E-Roghtia backup" || version is < 1 or > 2) throw new InvalidDataException();
            var parts = sheet.Cell("B4").GetValue<int>();
            if (parts is < 1 or > 10000) throw new InvalidDataException();
            var payload = version == 2
                ? Decrypt(string.Concat(Enumerable.Range(0, parts).Select(index => sheet.Cell(9 + index, 2).GetString())), sheet.Cell("B5").GetString(), sheet.Cell("B6").GetString(), sheet.Cell("B7").GetString(), DefaultBackupPassword)
                : string.Concat(Enumerable.Range(0, parts).Select(index => sheet.Cell(5 + index, 2).GetString()));
            backup = JsonSerializer.Deserialize<BackupDocument>(payload) ?? throw new InvalidDataException();
            backup.Validate();
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or ArgumentException)
        { return BadRequest(new AuthError("INVALID_BACKUP", "This Excel file is not a valid E-Roghtia backup.")); }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        try { await Merge(backup, UserId, cancellationToken); await transaction.CommitAsync(cancellationToken); return Ok(new { message = "Backup restored successfully." }); }
        catch (Exception exception) when (exception is DbUpdateException or InvalidDataException or JsonException)
        { await transaction.RollbackAsync(cancellationToken); return BadRequest(new AuthError("INVALID_BACKUP", "The backup could not be restored.")); }
    }

    private async Task Merge(BackupDocument backup, int userId, CancellationToken token)
    {
        var medications = await context.Medications.Where(x => x.UserId == userId).ToListAsync(token);
        var patients = await context.Patients.Where(x => x.UserId == userId).ToListAsync(token);
        var notes = await context.ClinicalNotes.Where(x => x.UserId == userId).ToListAsync(token);
        var instructions = await context.AdditionalInstructions.Where(x => x.UserId == userId).ToListAsync(token);
        var diagnostics = await context.DiagnosticInvestigations.Where(x => x.UserId == userId).ToListAsync(token);
        var medicationMap = new Dictionary<int, int>(); var patientMap = new Dictionary<int, int>(); var noteMap = new Dictionary<int, int>(); var instructionMap = new Dictionary<int, int>(); var diagnosticMap = new Dictionary<int, int>();
        foreach (var source in backup.Medications) { var target = medications.SingleOrDefault(x => x.Name.Equals(source.Name, StringComparison.OrdinalIgnoreCase)); if (target == null) { target = new Medication { UserId = userId }; context.Medications.Add(target); medications.Add(target); } target.Name = source.Name; target.Type = source.Type; target.Quantity = source.Quantity; target.Remarks = source.Remarks; medicationMap[source.Id] = target.Id; }
        foreach (var source in backup.Patients) { var target = patients.SingleOrDefault(x => x.Code.Equals(source.Code, StringComparison.OrdinalIgnoreCase)); if (target == null) { target = new Patient { UserId = userId }; context.Patients.Add(target); patients.Add(target); } target.Code = source.Code; target.Name = source.Name; target.Phone = source.Phone; target.Age = source.Age; target.Gender = source.Gender; target.Address = source.Address; patientMap[source.Id] = target.Id; }
        foreach (var source in backup.ClinicalNotes) { var target = notes.SingleOrDefault(x => x.Text.Equals(source.Text, StringComparison.OrdinalIgnoreCase)); if (target == null) { target = new ClinicalNote { UserId = userId, Text = source.Text }; context.ClinicalNotes.Add(target); notes.Add(target); } noteMap[source.Id] = target.Id; }
        foreach (var source in backup.AdditionalInstructions) { var target = instructions.SingleOrDefault(x => x.Text.Equals(source.Text, StringComparison.OrdinalIgnoreCase)); if (target == null) { target = new AdditionalInstruction { UserId = userId, Text = source.Text }; context.AdditionalInstructions.Add(target); instructions.Add(target); } instructionMap[source.Id] = target.Id; }
        foreach (var source in backup.Diagnostics) { var target = diagnostics.SingleOrDefault(x => x.Kind == source.Kind && x.Text.Equals(source.Text, StringComparison.OrdinalIgnoreCase)); if (target == null) { target = new DiagnosticInvestigation { UserId = userId, Kind = source.Kind, Text = source.Text }; context.DiagnosticInvestigations.Add(target); diagnostics.Add(target); } diagnosticMap[source.Id] = target.Id; }
        await context.SaveChangesAsync(token);
        medicationMap = backup.Medications.ToDictionary(x => x.Id, x => medications.Single(y => y.Name.Equals(x.Name, StringComparison.OrdinalIgnoreCase)).Id); patientMap = backup.Patients.ToDictionary(x => x.Id, x => patients.Single(y => y.Code.Equals(x.Code, StringComparison.OrdinalIgnoreCase)).Id); noteMap = backup.ClinicalNotes.ToDictionary(x => x.Id, x => notes.Single(y => y.Text.Equals(x.Text, StringComparison.OrdinalIgnoreCase)).Id); instructionMap = backup.AdditionalInstructions.ToDictionary(x => x.Id, x => instructions.Single(y => y.Text.Equals(x.Text, StringComparison.OrdinalIgnoreCase)).Id); diagnosticMap = backup.Diagnostics.ToDictionary(x => x.Id, x => diagnostics.Single(y => y.Kind == x.Kind && y.Text.Equals(x.Text, StringComparison.OrdinalIgnoreCase)).Id);
        if (backup.Doctor != null) { var doctor = await context.DoctorInformation.SingleOrDefaultAsync(x => x.LoggedInUserId == userId, token) ?? new DoctorInformation { LoggedInUserId = userId }; if (doctor.LoggedInUserId == userId && context.Entry(doctor).State == EntityState.Detached) context.DoctorInformation.Add(doctor); backup.Doctor.Apply(doctor); }
        var treatmentMap = new Dictionary<int, int>();
        foreach (var source in backup.Treatments) { var patientId = Map(patientMap, source.PatientId); var target = await context.Treatments.SingleOrDefaultAsync(x => x.UserId == userId && x.PatientId == patientId && x.RecordedAtUtc == source.RecordedAtUtc && x.BloodPressure == source.BloodPressure, token); if (target == null) { target = new Treatment { UserId = userId, PatientId = patientId, RecordedAtUtc = source.RecordedAtUtc, BloodPressure = source.BloodPressure, AdditionalInstructions = source.AdditionalInstructions }; context.Treatments.Add(target); await context.SaveChangesAsync(token); } treatmentMap[source.Id] = target.Id; }
        foreach (var item in backup.Items) if (!await context.PrescriptionItems.AnyAsync(x => x.TreatmentId == Map(treatmentMap, item.TreatmentId) && x.Position == item.Position, token)) context.PrescriptionItems.Add(item.ToEntity(Map(treatmentMap, item.TreatmentId), Map(medicationMap, item.MedicationId)));
        foreach (var link in backup.TreatmentNotes) if (!await context.TreatmentClinicalNotes.AnyAsync(x => x.TreatmentId == Map(treatmentMap, link.Left) && x.ClinicalNoteId == Map(noteMap, link.Right), token)) context.TreatmentClinicalNotes.Add(new() { TreatmentId = Map(treatmentMap, link.Left), ClinicalNoteId = Map(noteMap, link.Right) });
        foreach (var link in backup.TreatmentInstructions) if (!await context.TreatmentAdditionalInstructions.AnyAsync(x => x.TreatmentId == Map(treatmentMap, link.Left) && x.AdditionalInstructionId == Map(instructionMap, link.Right), token)) context.TreatmentAdditionalInstructions.Add(new() { TreatmentId = Map(treatmentMap, link.Left), AdditionalInstructionId = Map(instructionMap, link.Right) });
        foreach (var link in backup.TreatmentDiagnostics) if (!await context.TreatmentDiagnosticInvestigations.AnyAsync(x => x.TreatmentId == Map(treatmentMap, link.Left) && x.DiagnosticInvestigationId == Map(diagnosticMap, link.Right), token)) context.TreatmentDiagnosticInvestigations.Add(new() { TreatmentId = Map(treatmentMap, link.Left), DiagnosticInvestigationId = Map(diagnosticMap, link.Right) });
        var templates = await context.TreatmentTemplates.Where(x => x.UserId == userId).ToListAsync(token); foreach (var source in backup.Templates) { var target = templates.SingleOrDefault(x => x.Name.Equals(source.Name, StringComparison.OrdinalIgnoreCase)); if (target == null) { target = new TreatmentTemplate { UserId = userId, Name = source.Name }; context.TreatmentTemplates.Add(target); templates.Add(target); } target.DataJson = RemapTemplate(source.DataJson, medicationMap, noteMap, instructionMap, diagnosticMap); }
        await context.SaveChangesAsync(token);
    }
    private static string RemapTemplate(string value, Dictionary<int, int> medications, Dictionary<int, int> notes, Dictionary<int, int> instructions, Dictionary<int, int> diagnostics)
    {
        var root = JsonNode.Parse(value)?.AsObject() ?? throw new InvalidDataException();
        Remap(root, "ClinicalNoteIds", notes); Remap(root, "AdditionalInstructionIds", instructions); Remap(root, "DiagnosticIds", diagnostics); Remap(root, "InvestigationIds", diagnostics); Remap(root, "DiagnosticInvestigationIds", diagnostics);
        if (root["PrescriptionItems"] is JsonArray items) foreach (var item in items.OfType<JsonObject>()) if (item["MedicationId"]?.GetValue<int>() is int id) item["MedicationId"] = Map(medications, id);
        return root.ToJsonString();
    }
    private static void Remap(JsonObject root, string property, Dictionary<int, int> map)
    {
        if (root[property] is not JsonArray values) return;
        for (var index = 0; index < values.Count; index++) if (values[index]?.GetValue<int>() is int id) values[index] = Map(map, id);
    }
    private static int Map(Dictionary<int, int> map, int key) => map.TryGetValue(key, out var value) && value > 0 ? value : throw new InvalidDataException();
    private static EncryptedBackup Encrypt(string text, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16); var nonce = RandomNumberGenerator.GetBytes(12); var tag = new byte[16]; var plain = System.Text.Encoding.UTF8.GetBytes(text); var cipher = new byte[plain.Length];
        using var aes = new AesGcm(Rfc2898DeriveBytes.Pbkdf2(password, salt, 150000, HashAlgorithmName.SHA256, 32), 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return new(Convert.ToBase64String(cipher), Convert.ToBase64String(salt), Convert.ToBase64String(nonce), Convert.ToBase64String(tag));
    }
    private static string Decrypt(string cipherText, string salt, string nonce, string tag, string password)
    {
        try
        {
            var cipher = Convert.FromBase64String(cipherText);
            var plain = new byte[cipher.Length];
            var key = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(salt), 150000, HashAlgorithmName.SHA256, 32);
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(Convert.FromBase64String(nonce), cipher, Convert.FromBase64String(tag), plain);
            return System.Text.Encoding.UTF8.GetString(plain);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException) { throw new InvalidDataException("Invalid backup password."); }
    }
    private sealed record EncryptedBackup(string CipherText, string Salt, string Nonce, string Tag);
    public sealed class RestoreForm { public IFormFile? File { get; set; } }
    public sealed class BackupDocument { public DoctorBackup? Doctor { get; set; } public List<MedicationBackup> Medications { get; set; } = []; public List<PatientBackup> Patients { get; set; } = []; public List<TextBackup> ClinicalNotes { get; set; } = []; public List<TextBackup> AdditionalInstructions { get; set; } = []; public List<DiagnosticBackup> Diagnostics { get; set; } = []; public List<TemplateBackup> Templates { get; set; } = []; public List<TreatmentBackup> Treatments { get; set; } = []; public List<ItemBackup> Items { get; set; } = []; public List<LinkBackup> TreatmentNotes { get; set; } = []; public List<LinkBackup> TreatmentInstructions { get; set; } = []; public List<LinkBackup> TreatmentDiagnostics { get; set; } = []; public void Validate() { if (Medications.Any(x => !x.Valid) || Patients.Any(x => !x.Valid) || Treatments.Any(x => !x.Valid) || Items.Any(x => !x.Valid)) throw new InvalidDataException(); } }
    public sealed record MedicationBackup(int Id, string Name, string Type, int Quantity, string Remarks) { public static MedicationBackup From(Medication x) => new(x.Id, x.Name, x.Type, x.Quantity, x.Remarks); public bool Valid => Id > 0 && Name.Length is > 0 and <= 200 && Type.Length is > 0 and <= 100 && Quantity >= 0 && Remarks.Length <= 1000; }
    public sealed record PatientBackup(int Id, string Code, string Name, string Phone, int Age, string Gender, string Address) { public static PatientBackup From(Patient x) => new(x.Id, x.Code, x.Name, x.Phone, x.Age, x.Gender, x.Address); public bool Valid => Id > 0 && Code.Length is > 0 and <= 32 && Name.Length is > 0 and <= 200 && Phone.Length is > 0 and <= 32 && Age is >= 0 and <= 150 && Gender.Length is > 0 and <= 16 && Address.Length is > 0 and <= 1000; }
    public sealed record TextBackup(int Id, string Text);
    public sealed record DiagnosticBackup(int Id, string Kind, string Text) { public static DiagnosticBackup From(DiagnosticInvestigation x) => new(x.Id, x.Kind, x.Text); }
    public sealed record TemplateBackup(int Id, string Name, string DataJson) { public static TemplateBackup From(TreatmentTemplate x) => new(x.Id, x.Name, x.DataJson); }
    public sealed record TreatmentBackup(int Id, int PatientId, DateTime RecordedAtUtc, string BloodPressure, string AdditionalInstructions) { public static TreatmentBackup From(Treatment x) => new(x.Id, x.PatientId, x.RecordedAtUtc, x.BloodPressure, x.AdditionalInstructions); public bool Valid => Id > 0 && PatientId > 0 && BloodPressure.Length <= 16 && AdditionalInstructions.Length <= 2000; }
    public sealed record ItemBackup(int Id, int TreatmentId, int MedicationId, int Position, string MedicationName, string MedicationType, int Dose, string Frequency, string Duration, bool StockDeducted) { public static ItemBackup From(PrescriptionItem x) => new(x.Id, x.TreatmentId, x.MedicationId, x.Position, x.MedicationName, x.MedicationType, x.Dose, x.Frequency, x.Duration, x.StockDeducted); public bool Valid => Id > 0 && TreatmentId > 0 && MedicationId > 0 && Position >= 0 && Dose > 0 && MedicationName.Length is > 0 and <= 200 && MedicationType.Length is > 0 and <= 100 && Frequency.Length is > 0 and <= 64 && Duration.Length is > 0 and <= 100; public PrescriptionItem ToEntity(int treatmentId, int medicationId) => new() { TreatmentId = treatmentId, MedicationId = medicationId, Position = Position, MedicationName = MedicationName, MedicationType = MedicationType, Dose = Dose, Frequency = Frequency, Duration = Duration, StockDeducted = StockDeducted }; }
    public sealed record LinkBackup(int Left, int Right);
    public sealed class DoctorBackup { public string DoctorNameEnglish { get; set; } = ""; public string DoctorNamePashto { get; set; } = ""; public string DoctorProfessionPashto { get; set; } = ""; public string DoctorProfessionEnglish { get; set; } = ""; public string HospitalNamePashto { get; set; } = ""; public string HospitalAddress { get; set; } = ""; public string HospitalPhoneNumbers { get; set; } = ""; public bool PrintOnA5 { get; set; } public bool PrintGrayscale { get; set; } public string? DoctorPhoto { get; set; } public string? DoctorLogo { get; set; } public string? HospitalLogo { get; set; } public DoctorBackup() { } public DoctorBackup(DoctorInformation x) { DoctorNameEnglish=x.DoctorNameEnglish; DoctorNamePashto=x.DoctorNamePashto; DoctorProfessionPashto=x.DoctorProfessionPashto; DoctorProfessionEnglish=x.DoctorProfessionEnglish; HospitalNamePashto=x.HospitalNamePashto; HospitalAddress=x.HospitalAddress; HospitalPhoneNumbers=x.HospitalPhoneNumbers; PrintOnA5=x.PrintOnA5; PrintGrayscale=x.PrintGrayscale; DoctorPhoto=Encode(x.DoctorPhoto); DoctorLogo=Encode(x.DoctorLogo); HospitalLogo=Encode(x.HospitalLogo); } public void Apply(DoctorInformation x) { x.DoctorNameEnglish=DoctorNameEnglish; x.DoctorNamePashto=DoctorNamePashto; x.DoctorProfessionPashto=DoctorProfessionPashto; x.DoctorProfessionEnglish=DoctorProfessionEnglish; x.HospitalNamePashto=HospitalNamePashto; x.HospitalAddress=HospitalAddress; x.HospitalPhoneNumbers=HospitalPhoneNumbers; x.PrintOnA5=PrintOnA5; x.PrintGrayscale=PrintGrayscale; x.DoctorPhoto=Decode(DoctorPhoto); x.DoctorLogo=Decode(DoctorLogo); x.HospitalLogo=Decode(HospitalLogo); } private static string? Encode(byte[]? x) => x == null ? null : Convert.ToBase64String(x); private static byte[]? Decode(string? x) => string.IsNullOrEmpty(x) ? null : Convert.FromBase64String(x); }
}
