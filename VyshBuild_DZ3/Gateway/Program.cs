using System.Net.Http.Json;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
using var store = new HttpClient
{
    BaseAddress = new Uri(Environment.GetEnvironmentVariable("STORE_URL") ?? "http://localhost:5001"),
    Timeout = TimeSpan.FromSeconds(15)
};
using var analyze = new HttpClient
{
    BaseAddress = new Uri(Environment.GetEnvironmentVariable("ANALYZE_URL") ?? "http://localhost:5002"),
    Timeout = TimeSpan.FromSeconds(30)
};

app.MapGet("/", () => Results.Redirect("/dashboard"));
app.MapGet("/dashboard", () => Results.File(
    Path.Combine(app.Environment.ContentRootPath, "wwwroot", "dashboard.html"), "text/html"));

// Один HTTP-запрос клиента: сохранить -> проанализировать -> вернуть отчёт.
app.MapPost("/submissions", async (HttpRequest request) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "Нужен multipart/form-data." });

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
    var file = form.Files.GetFile("file");
    if (string.IsNullOrWhiteSpace(student) || string.IsNullOrWhiteSpace(assignmentId) || file == null)
        return Results.BadRequest(new { error = "Нужны student, assignmentId и file." });
    if (student.Length > 120 || assignmentId.Length > 80)
        return Results.BadRequest(new { error = "Слишком длинные метаданные." });
    if (file.Length > 10 * 1024 * 1024)
        return Results.BadRequest(new { error = "Размер файла не должен превышать 10 МБ." });

    SubmissionInfo? submission;
    try
    {
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(student), "student");
        multipart.Add(new StringContent(assignmentId), "assignmentId");
        multipart.Add(new StreamContent(file.OpenReadStream()), "file", file.FileName);
        using var saved = await store.PostAsync("/internal/submissions", multipart);
        if (!saved.IsSuccessStatusCode)
        {
            if ((int)saved.StatusCode >= 500)
                return Results.Json(new { error = "Ошибка Store при сохранении сдачи." }, statusCode: 502);
            return Results.Content(await saved.Content.ReadAsStringAsync(), "application/json",
                statusCode: (int)saved.StatusCode);
        }
        submission = await saved.Content.ReadFromJsonAsync<SubmissionInfo>();
        if (submission == null)
            return Results.Json(new { error = "Store вернул некорректный ответ." }, statusCode: 502);
    }
    catch (JsonException)
    {
        return Results.Json(new { error = "Store вернул некорректный ответ." }, statusCode: 502);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "Store недоступен: сдача не сохранена." }, statusCode: 503);
    }
    catch (TaskCanceledException)
    {
        return Results.Json(new { error = "Превышено время ожидания Store." }, statusCode: 504);
    }

    // При сбое Analyze файл остаётся в Store, а клиент получает ID сдачи.
    try
    {
        var analysisRequest = new AnalysisRequest(submission.SubmissionId,
            submission.ArtifactId, submission.Student, submission.AssignmentId,
            submission.FileName);
        using var checkedResponse = await analyze.PostAsJsonAsync("/internal/reports", analysisRequest);
        if (!checkedResponse.IsSuccessStatusCode)
            return Results.Json(new
            {
                error = "Сдача сохранена, но анализ не выполнен.",
                submissionId = submission.SubmissionId,
                artifactId = submission.ArtifactId
            }, statusCode: (int)checkedResponse.StatusCode == 504 ? 504 : 502);

        var report = await checkedResponse.Content.ReadFromJsonAsync<BuildReport>();
        if (report == null)
            return Results.Json(new { error = "Analyze вернул некорректный ответ.",
                submissionId = submission.SubmissionId }, statusCode: 502);
        return Results.Json(new
        {
            submissionId = submission.SubmissionId,
            artifactId = submission.ArtifactId,
            reportId = report.ReportId,
            success = report.Success,
            status = report.Status,
            details = report.Details
        }, statusCode: 201);
    }
    catch (JsonException)
    {
        return Results.Json(new { error = "Analyze вернул некорректный ответ.",
            submissionId = submission.SubmissionId,
            artifactId = submission.ArtifactId }, statusCode: 502);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "Сдача сохранена, но Analyze недоступен.",
            submissionId = submission.SubmissionId,
            artifactId = submission.ArtifactId }, statusCode: 502);
    }
    catch (TaskCanceledException)
    {
        return Results.Json(new { error = "Сдача сохранена, но Analyze не ответил вовремя.",
            submissionId = submission.SubmissionId,
            artifactId = submission.ArtifactId }, statusCode: 504);
    }
});

app.MapGet("/submissions/{id:guid}", (Guid id) =>
    Forward(store, $"/internal/submissions/{id}", "Store"));
app.MapGet("/reports/{id:guid}", (Guid id) =>
    Forward(analyze, $"/internal/reports/{id}", "Analyze"));
app.MapGet("/assignments/{assignmentId}/reports", (string assignmentId) =>
    Forward(analyze, $"/internal/assignments/{Uri.EscapeDataString(assignmentId)}/reports", "Analyze"));
app.MapGet("/artifacts/{id:guid}", async (Guid id) =>
{
    try
    {
        using var response = await store.GetAsync($"/internal/artifacts/{id}");
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode >= 500)
                return Results.Json(new { error = "Ошибка Store при получении файла." }, statusCode: 502);
            return Results.Content(await response.Content.ReadAsStringAsync(), "application/json",
                statusCode: (int)response.StatusCode);
        }
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var name = response.Content.Headers.ContentDisposition?.FileNameStar ??
                   response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "artifact.bin";
        return Results.File(bytes, "application/octet-stream", name);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "Store недоступен." }, statusCode: 503);
    }
    catch (TaskCanceledException)
    {
        return Results.Json(new { error = "Превышено время ожидания Store." }, statusCode: 504);
    }
});

app.Run();

static async Task<IResult> Forward(HttpClient client, string path, string service)
{
    try
    {
        using var response = await client.GetAsync(path);
        if ((int)response.StatusCode >= 500)
            return Results.Json(new { error = $"Ошибка сервиса {service}." }, statusCode: 502);
        return Results.Content(await response.Content.ReadAsStringAsync(), "application/json",
            statusCode: (int)response.StatusCode);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = $"Сервис {service} недоступен." }, statusCode: 503);
    }
    catch (TaskCanceledException)
    {
        return Results.Json(new { error = $"Превышено время ожидания {service}." }, statusCode: 504);
    }
}

record SubmissionInfo(Guid SubmissionId, Guid ArtifactId, string Student,
    string AssignmentId, string FileName, long Size, DateTimeOffset SubmittedAt);
record AnalysisRequest(Guid SubmissionId, Guid ArtifactId, string Student,
    string AssignmentId, string FileName);
record BuildReport(Guid ReportId, Guid SubmissionId, Guid ArtifactId, string Student,
    string AssignmentId, string FileName, bool Success, string Status, string Details,
    DateTimeOffset CheckedAt);
