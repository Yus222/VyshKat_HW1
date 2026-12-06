using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var root = Path.GetFullPath(Environment.GetEnvironmentVariable("DATA_DIR") ?? "data");
Directory.CreateDirectory(root);
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
using var store = new HttpClient
{
    BaseAddress = new Uri(Environment.GetEnvironmentVariable("STORE_URL") ?? "http://localhost:5001"),
    Timeout = TimeSpan.FromSeconds(15)
};

// Анализатор читает артефакт по HTTP, не имея доступа к хранилищу Store.
app.MapPost("/internal/reports", async (AnalysisRequest input) =>
{
    if (input.SubmissionId == Guid.Empty || input.ArtifactId == Guid.Empty ||
        string.IsNullOrWhiteSpace(input.AssignmentId) || string.IsNullOrWhiteSpace(input.Student))
        return Results.BadRequest(new { error = "Недостаточно данных сдачи." });

    var path = Path.Combine(root, input.SubmissionId + ".json");
    if (File.Exists(path))
        return Results.Content(await File.ReadAllTextAsync(path), "application/json");

    byte[] content;
    try
    {
        using var response = await store.GetAsync($"/internal/artifacts/{input.ArtifactId}");
        if (!response.IsSuccessStatusCode)
            return Results.Json(new { error = "Не удалось получить файл из Store." }, statusCode: 502);
        content = await response.Content.ReadAsByteArrayAsync();
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "Store недоступен." }, statusCode: 503);
    }
    catch (TaskCanceledException)
    {
        return Results.Json(new { error = "Превышено время ожидания Store." }, statusCode: 504);
    }

    var (success, details) = Check(input.FileName, content);
    var report = new BuildReport(input.SubmissionId, input.SubmissionId, input.ArtifactId,
        input.Student, input.AssignmentId, input.FileName, success,
        success ? "SUCCESS" : "FAILED", details, DateTimeOffset.UtcNow);
    var temp = path + "." + Guid.NewGuid() + ".tmp";
    await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(report, json));
    File.Move(temp, path, true);
    return Results.Json(report, statusCode: 201);
});

app.MapGet("/internal/reports/{id:guid}", async (Guid id) =>
{
    var path = Path.Combine(root, id + ".json");
    return File.Exists(path)
        ? Results.Content(await File.ReadAllTextAsync(path), "application/json")
        : Results.NotFound(new { error = "Отчёт не найден." });
});

app.MapGet("/internal/assignments/{assignmentId}/reports", async (string assignmentId) =>
{
    var reports = new List<BuildReport>();
    foreach (var path in Directory.EnumerateFiles(root, "*.json"))
    {
        var report = JsonSerializer.Deserialize<BuildReport>(await File.ReadAllTextAsync(path), json);
        if (report != null && report.AssignmentId == assignmentId)
            reports.Add(report);
    }
    reports.Sort((a, b) => b.CheckedAt.CompareTo(a.CheckedAt));
    return Results.Ok(new
    {
        assignmentId,
        total = reports.Count,
        successful = reports.Count(x => x.Success),
        failed = reports.Count(x => !x.Success),
        reports
    });
});

app.Run();

// Эвристика, а не компиляция произвольного кода.
static (bool Success, string Details) Check(string fileName, byte[] bytes)
{
    if (bytes.Length == 0)
        return (false, "Файл пустой.");

    var extension = Path.GetExtension(fileName).ToLowerInvariant();
    if (extension == ".zip")
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var names = archive.Entries.Where(x => x.Length > 0)
                .Select(x => x.FullName.Replace('\\', '/'))
                .ToArray();
            var hasSource = names.Any(IsSource);
            var hasEntryOrBuildFile = names.Any(x =>
            {
                var name = Path.GetFileName(x);
                return name.Equals("Program.cs", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("main.c", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("main.cpp", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("main.py", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("main.go", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("Makefile", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("package.json", StringComparison.OrdinalIgnoreCase) ||
                       name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
            });
            return hasSource && hasEntryOrBuildFile
                ? (true, "Найдены исходники и точка входа либо файл сборки.")
                : (false, "В архиве нет исходников или точки входа/файла сборки.");
        }
        catch (InvalidDataException)
        {
            return (false, "Архив ZIP повреждён.");
        }
    }

    if (!IsSource(fileName))
        return (false, "Неподдерживаемый тип файла: ожидается исходник или ZIP.");
    return (true, "Исходный файл не пустой, расширение распознано.");
}

static bool IsSource(string name)
{
    var ext = Path.GetExtension(name).ToLowerInvariant();
    return ext is ".cs" or ".c" or ".cpp" or ".py" or ".go" or ".java" or ".js" or ".ts";
}

record AnalysisRequest(Guid SubmissionId, Guid ArtifactId, string Student,
    string AssignmentId, string FileName);
record BuildReport(Guid ReportId, Guid SubmissionId, Guid ArtifactId, string Student,
    string AssignmentId, string FileName, bool Success, string Status, string Details,
    DateTimeOffset CheckedAt);
