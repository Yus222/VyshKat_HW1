using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var root = Path.GetFullPath(Environment.GetEnvironmentVariable("DATA_DIR") ?? "data");
var filesDir = Path.Combine(root, "artifacts");
var submissionsDir = Path.Combine(root, "submissions");
Directory.CreateDirectory(filesDir);
Directory.CreateDirectory(submissionsDir);
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

// Store отвечает только за файлы и метаданные сдач.
app.MapPost("/internal/submissions", async (HttpRequest request) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "Ожидается multipart/form-data." });

    IFormCollection form;
    try
    {
        form = await request.ReadFormAsync();
    }
    catch (InvalidDataException)
    {
        return Results.BadRequest(new { error = "Некорректные данные формы." });
    }
    catch (BadHttpRequestException ex)
    {
        return Results.Json(new { error = "Не удалось прочитать запрос." }, statusCode: ex.StatusCode);
    }
    var student = form["student"].ToString().Trim();
    var assignmentId = form["assignmentId"].ToString().Trim();
    var upload = form.Files.GetFile("file");

    if (student.Length == 0 || assignmentId.Length == 0 || upload == null)
        return Results.BadRequest(new { error = "Нужны student, assignmentId и file." });
    if (student.Length > 120 || assignmentId.Length > 80)
        return Results.BadRequest(new { error = "Слишком длинные метаданные." });
    if (upload.Length > 10 * 1024 * 1024)
        return Results.BadRequest(new { error = "Размер файла не должен превышать 10 МБ." });

    var originalName = Path.GetFileName(upload.FileName.Replace('\\', '/'));
    if (string.IsNullOrWhiteSpace(originalName))
        return Results.BadRequest(new { error = "Имя файла не указано." });

    var submissionId = Guid.NewGuid();
    var artifactId = Guid.NewGuid();
    var artifactPath = Path.Combine(filesDir, artifactId + ".bin");

    await using (var stream = File.Create(artifactPath))
        await upload.CopyToAsync(stream);

    var submission = new SubmissionInfo(submissionId, artifactId, student,
        assignmentId, originalName, upload.Length, DateTimeOffset.UtcNow);
    await File.WriteAllTextAsync(Path.Combine(filesDir, artifactId + ".name"), originalName);
    await File.WriteAllTextAsync(Path.Combine(submissionsDir, submissionId + ".json"),
        JsonSerializer.Serialize(submission, json));

    return Results.Json(submission, statusCode: 201);
});

app.MapGet("/internal/submissions/{id:guid}", async (Guid id) =>
{
    var path = Path.Combine(submissionsDir, id + ".json");
    return File.Exists(path)
        ? Results.Content(await File.ReadAllTextAsync(path), "application/json")
        : Results.NotFound(new { error = "Сдача не найдена." });
});

app.MapGet("/internal/artifacts/{id:guid}", async (Guid id) =>
{
    var path = Path.Combine(filesDir, id + ".bin");
    if (!File.Exists(path))
        return Results.NotFound(new { error = "Файл не найден." });
    var namePath = Path.Combine(filesDir, id + ".name");
    var name = File.Exists(namePath) ? await File.ReadAllTextAsync(namePath) : "source.bin";
    return Results.File(File.OpenRead(path), "application/octet-stream", name);
});

app.Run();

record SubmissionInfo(Guid SubmissionId, Guid ArtifactId, string Student,
    string AssignmentId, string FileName, long Size, DateTimeOffset SubmittedAt);
