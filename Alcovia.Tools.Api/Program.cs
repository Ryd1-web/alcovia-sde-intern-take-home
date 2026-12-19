using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<DataStore>();
builder.Services.AddSingleton<ActionLog>();
builder.Services.AddSingleton<ToolEngine>();
var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { ok = true }));
app.MapGet("/tools", () => Results.Ok(ToolCatalog.All));
app.MapPost("/reset", async (DataStore store, ActionLog log) =>
{
    await store.ResetAsync();
    await log.ClearAsync();
    return Results.Ok(new { ok = true, data = new { reset = true } });
});
app.MapPost("/tools/{toolName}", async (string toolName, ToolRequest request, ToolEngine engine) =>
{
    try
    {
        var result = await engine.ExecuteAsync(toolName, request);
        return Results.Json(result, statusCode: result.Ok ? 200 : result.Error?.Code switch
        {
            "forbidden" => 403, "not_found" => 404, "invalid_request" => 400, "needs_clarification" => 409, _ => 400
        });
    }
    catch (Exception)
    {
        return Results.Json(new ToolResponse(false, null, new ToolError("invalid_request", "The request could not be processed.")), statusCode: 400);
    }
});
app.Run();

public partial class Program { }

public sealed record ToolRequest(
    [property: JsonPropertyName("caller_id")] string CallerId,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("args")] JsonObject? Args);
public sealed record ToolError(string Code, string Message);
public sealed record ToolResponse(bool Ok, object? Data, ToolError? Error)
{
    public static ToolResponse Success(object data) => new(true, data, null);
    public static ToolResponse Fail(string code, string message) => new(false, null, new(code, message));
}

public sealed class DataStore
{
    private readonly string _directory;
    private readonly Dictionary<string, JsonNode> _original = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonNode> _data = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);
    public DateTimeOffset Now { get; }
    public string TimeZone { get; }
    private static readonly string[] Files = ["students", "parents", "coaches", "roadmaps", "sessions", "progress_logs", "faqs", "meta"];

    public DataStore(IWebHostEnvironment env)
    {
        _directory = Path.Combine(env.ContentRootPath, "data");
        if (!Directory.Exists(_directory)) _directory = Path.Combine(AppContext.BaseDirectory, "data");
        foreach (var file in Files)
        {
            var node = JsonNode.Parse(File.ReadAllText(Path.Combine(_directory, file + ".json"))) ?? throw new InvalidDataException(file);
            _original[file] = node.DeepClone(); _data[file] = node;
        }
        var meta = Obj(_data["meta"]!);
        Now = DateTimeOffset.Parse(Str(meta, "now"), CultureInfo.InvariantCulture);
        TimeZone = Str(meta, "timezone");
    }
    public JsonArray Array(string name) => (JsonArray)_data[name]!;
    public async Task ResetAsync()
    {
        await _gate.WaitAsync(); try { foreach (var kv in _original) _data[kv.Key] = kv.Value.DeepClone(); } finally { _gate.Release(); }
    }
    public async Task<T> LockedAsync<T>(Func<Task<T>> action) { await _gate.WaitAsync(); try { return await action(); } finally { _gate.Release(); } }
    public async Task MutateAsync(Action action) { await _gate.WaitAsync(); try { action(); } finally { _gate.Release(); } }
    public static JsonObject Obj(JsonNode n) => (JsonObject)n;
    public static string Str(JsonObject o, string key) => o[key]?.GetValue<string>() ?? "";
    public static string? NullableStr(JsonObject o, string key) => o[key]?.GetValue<string>();
}

public sealed class ActionLog(IWebHostEnvironment env)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string PathName => Path.Combine(env.ContentRootPath, "actions_log.jsonl");
    public async Task AppendAsync(object entry)
    {
        await _gate.WaitAsync(); try { await File.AppendAllTextAsync(PathName, JsonSerializer.Serialize(entry) + Environment.NewLine); } finally { _gate.Release(); }
    }
    public async Task ClearAsync()
    {
        await _gate.WaitAsync(); try { await File.WriteAllTextAsync(PathName, ""); } finally { _gate.Release(); }
    }
    public async Task<int> CountReschedulesAsync(string studentId, DateTimeOffset start, DateTimeOffset end)
    {
        await _gate.WaitAsync(); try
        {
            if (!File.Exists(PathName)) return 0;
            return (await File.ReadAllLinesAsync(PathName)).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => JsonNode.Parse(x)!.AsObject())
                .Count(x => DataStore.Str(x,"action") == "reschedule_session" && DataStore.Str(x,"student_id") == studentId &&
                    DateTimeOffset.TryParse(DataStore.Str(x,"created_at"), out var d) && d >= start && d <= end);
        } finally { _gate.Release(); }
    }
}

public sealed class ToolEngine(DataStore db, ActionLog log)
{
    private static readonly HashSet<string> Roles = ["teen", "parent", "coach"];
    private static readonly string[] DateFormats = ["yyyy-MM-dd", "dd/MM/yyyy", "d/M/yyyy"];
    private JsonArray Students => db.Array("students");
    private JsonArray Parents => db.Array("parents");
    private JsonArray Coaches => db.Array("coaches");
    private JsonArray Sessions => db.Array("sessions");

    public async Task<ToolResponse> ExecuteAsync(string tool, ToolRequest req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.CallerId) || !Roles.Contains(req.Role ?? "")) return ToolResponse.Fail("invalid_request", "Provide a valid caller_id and role (teen, parent or coach).");
        var args = req.Args ?? new JsonObject();
        if (!CallerExists(req)) return ToolResponse.Fail("forbidden", "The caller identity does not match a known account for the supplied role.");
        return tool switch
        {
            "list_students" => ListStudents(req, args),
            "get_roadmap" => GetRoadmap(req, Required(args,"student_id")),
            "list_sessions" => ListSessions(req, Required(args,"student_id"), Optional(args,"status")),
            "get_progress" => GetProgress(req, Required(args,"student_id"), Optional(args,"from"), Optional(args,"to")),
            "search_faqs" => SearchFaqs(req, Required(args,"query")),
            "reschedule_session" => await Reschedule(req, Required(args,"session_id"), Required(args,"new_datetime")),
            "escalate_to_coach" => await Escalate(req, Required(args,"student_id"), Required(args,"reason"), Required(args,"summary")),
            "log_feedback" => await Feedback(req, Required(args,"student_id"), Required(args,"text")),
            _ => ToolResponse.Fail("not_found", "Unknown tool. Call GET /tools to see available tools.")
        };
    }
    private bool CallerExists(ToolRequest r) => r.Role switch
    {
        "teen" => Students.Any(x => DataStore.Str(DataStore.Obj(x!),"student_id") == r.CallerId),
        "parent" => Parents.Any(x => DataStore.Str(DataStore.Obj(x!),"parent_id") == r.CallerId),
        "coach" => Coaches.Any(x => DataStore.Str(DataStore.Obj(x!),"coach_id") == r.CallerId),
        _ => false
    };
    private JsonObject? Student(string id) => Students.Select(x => DataStore.Obj(x!)).FirstOrDefault(x => DataStore.Str(x,"student_id") == id);
    private bool CanAccess(ToolRequest r, string id)
    {
        var s = Student(id); if (s is null) return false;
        return r.Role switch
        {
            "teen" => r.CallerId == id,
            "parent" => (s["parent_ids"] as JsonArray)?.Any(x => x?.GetValue<string>() == r.CallerId) == true,
            "coach" => DataStore.Str(s,"coach_id") == r.CallerId,
            _ => false
        };
    }
    private ToolResponse CheckStudent(ToolRequest r, string id) => Student(id) is null ? ToolResponse.Fail("not_found", "Student was not found.") : !CanAccess(r,id) ? ToolResponse.Fail("forbidden", "You are not authorised to access this student.") : ToolResponse.Success(new { });
    private static string Required(JsonObject a,string k) => a[k]?.GetValue<string>()?.Trim() ?? "";
    private static string? Optional(JsonObject a,string k) => a[k]?.GetValue<string>();
    private ToolResponse ListStudents(ToolRequest r, JsonObject a)
    {
        var name = Optional(a,"name")?.Trim();
        var rows = Students.Select(x => DataStore.Obj(x!)).Where(s =>
            (r.Role switch { "teen" => DataStore.Str(s,"student_id") == r.CallerId, "parent" => (s["parent_ids"] as JsonArray)?.Any(x=>x?.GetValue<string>()==r.CallerId)==true, "coach" => DataStore.Str(s,"coach_id")==r.CallerId, _=>false }) &&
            (string.IsNullOrEmpty(name) || DataStore.Str(s,"name").Contains(name,StringComparison.OrdinalIgnoreCase)))
            .Select(s => new { student_id=DataStore.Str(s,"student_id"), name=DataStore.Str(s,"name").Trim(), grade=s["grade"]!.GetValue<int>(), coach_id=DataStore.Str(s,"coach_id"), status=DataStore.Str(s,"status") }).ToArray();
        return ToolResponse.Success(new { students=rows });
    }
    private ToolResponse GetRoadmap(ToolRequest r,string id)
    {
        if (id=="") return ToolResponse.Fail("invalid_request","student_id is required.");
        var check=CheckStudent(r,id); if(!check.Ok)return check;
        var item=db.Array("roadmaps").Select(x=>DataStore.Obj(x!)).FirstOrDefault(x=>DataStore.Str(x,"student_id")==id);
        return item is null ? ToolResponse.Fail("not_found","No roadmap is available for this student.") : ToolResponse.Success(item.DeepClone());
    }
    private ToolResponse ListSessions(ToolRequest r,string id,string? status)
    {
        if(id=="")return ToolResponse.Fail("invalid_request","student_id is required."); var check=CheckStudent(r,id);if(!check.Ok)return check;
        if(status is not null && status is not ("upcoming" or "past"))return ToolResponse.Fail("invalid_request","status must be 'upcoming', 'past' or omitted.");
        var rows=Sessions.Select(x=>DataStore.Obj(x!)).Where(x=>DataStore.Str(x,"student_id")==id)
            .GroupBy(x=>DataStore.Str(x,"session_id")).Select(g=>g.First())
            .Select(x=>new { session=x, start=ParseTimestamp(DataStore.Str(x,"start")) })
            .Where(x=>status==null || (status=="upcoming" ? x.start>=db.Now && DataStore.Str(x.session,"status")=="scheduled" : x.start<db.Now || DataStore.Str(x.session,"status") is "completed" or "cancelled"))
            .OrderBy(x=>x.start).Select(x=>(object)new { session_id=DataStore.Str(x.session,"session_id"), student_id=id, type=DataStore.Str(x.session,"type"), mentor_name=DataStore.Str(x.session,"mentor_name"), start=DataStore.Str(x.session,"start"), duration_min=x.session["duration_min"]?.GetValue<int>()??0, status=DataStore.Str(x.session,"status"), summary=DataStore.NullableStr(x.session,"summary_for_family") }).ToArray();
        return ToolResponse.Success(new { sessions=rows });
    }
    private ToolResponse GetProgress(ToolRequest r,string id,string? from,string? to)
    {
        if(id=="")return ToolResponse.Fail("invalid_request","student_id is required.");var check=CheckStudent(r,id);if(!check.Ok)return check;
        if(!TryDate(from,out var f) || !TryDate(to,out var t))return ToolResponse.Fail("invalid_request","Dates must use YYYY-MM-DD or DD/MM/YYYY.");
        if(f.HasValue&&t.HasValue&&f>t)return ToolResponse.Fail("invalid_request","from must be on or before to.");
        var rows=db.Array("progress_logs").Select(x=>DataStore.Obj(x!)).Where(x=>DataStore.Str(x,"student_id")==id && TryDate(DataStore.Str(x,"date"),out var d) && (!f.HasValue||d>=f) && (!t.HasValue||d<=t))
            .Select(x=>new { log_id=DataStore.Str(x,"log_id"),student_id=id,date=NormalizeDate(DataStore.Str(x,"date")),text=DataStore.Str(x,"text") })
            .OrderBy(x=>DateOnly.ParseExact(x.date,"yyyy-MM-dd")).ToArray();
        return ToolResponse.Success(new { entries=rows });
    }
    private ToolResponse SearchFaqs(ToolRequest r,string query)
    {
        if(string.IsNullOrWhiteSpace(query))return ToolResponse.Fail("invalid_request","query is required.");
        var tokens=Tokenize(query); var faqs=db.Array("faqs").Select(x=>DataStore.Obj(x!)).Where(x=>DataStore.Str(x,"audience")=="all" || (r.Role=="coach"&&DataStore.Str(x,"audience")=="internal"))
            .Select(x=>new { item=x, score=Score(tokens,Tokenize(DataStore.Str(x,"question")+" "+DataStore.Str(x,"answer"))) })
            .Where(x=>x.score>0).OrderByDescending(x=>x.score).ThenByDescending(x=>DataStore.Str(x.item,"updated_at"),StringComparer.Ordinal).ToList();
        if(faqs.Count==0)return ToolResponse.Fail("not_found","No FAQ matches that question. Please ask a more specific question.");
        var top=faqs[0]; var tied=faqs.Where(x=>x.score==top.score).ToList();
        var conflicting=tied.GroupBy(x=>DataStore.Str(x.item,"question"),StringComparer.OrdinalIgnoreCase).Any(g=>g.Count()>1 && g.Select(x=>DataStore.Str(x.item,"answer")).Distinct().Count()>1);
        if(conflicting)return ToolResponse.Fail("needs_clarification","The FAQ contains conflicting answers to this question. Do not state either policy as definitive; ask the user to contact their coach for confirmation.");
        var results=faqs.Take(5).Select(x=>new { faq_id=DataStore.Str(x.item,"faq_id"),question=DataStore.Str(x.item,"question"),answer=DataStore.Str(x.item,"answer"),updated_at=DataStore.Str(x.item,"updated_at") }).ToArray();
        return ToolResponse.Success(new { results });
    }
    private async Task<ToolResponse> Reschedule(ToolRequest r,string sessionId,string newDate)
    {
        if(sessionId==""||newDate=="")return ToolResponse.Fail("invalid_request","session_id and new_datetime are required.");
        if(!Regex.IsMatch(newDate,@"(Z|[+-]\d{2}:\d{2})$",RegexOptions.IgnoreCase) || !DateTimeOffset.TryParse(newDate,CultureInfo.InvariantCulture,DateTimeStyles.None,out var target))return ToolResponse.Fail("invalid_request","new_datetime must be an ISO-8601 timestamp with an explicit timezone.");
        return await db.LockedAsync(async () => {
            var s=Sessions.Select(x=>DataStore.Obj(x!)).GroupBy(x=>DataStore.Str(x,"session_id")).Select(g=>g.First()).FirstOrDefault(x=>DataStore.Str(x,"session_id")==sessionId);
            if(s is null)return ToolResponse.Fail("not_found","Session was not found."); var sid=DataStore.Str(s,"student_id"); if(!CanAccess(r,sid))return ToolResponse.Fail("forbidden","You are not authorised to reschedule this session.");
            if(DataStore.Str(s,"status")!="scheduled")return ToolResponse.Fail("invalid_request","Only scheduled sessions can be rescheduled.");
            if(ParseTimestamp(DataStore.Str(s,"start"))<db.Now)return ToolResponse.Fail("invalid_request","A session in the past cannot be rescheduled.");
            if(target<db.Now.AddHours(24))return ToolResponse.Fail("invalid_request","Rescheduling requires at least 24 hours' notice.");
            var zone=TimeZoneInfo.FindSystemTimeZoneById(db.TimeZone);
            var local=TimeZoneInfo.ConvertTime(target,zone);
            if(local.Month==12 && local.Day>=30 || local.Month==1 && local.Day<=3)return ToolResponse.Fail("invalid_request","No sessions are held during the programme winter break (30 December–3 January).");
            var actionMonth=TimeZoneInfo.ConvertTime(db.Now,zone);
            var monthStart=new DateTimeOffset(actionMonth.Year,actionMonth.Month,1,0,0,0,actionMonth.Offset); var monthEnd=monthStart.AddMonths(1).AddTicks(-1);
            if(await log.CountReschedulesAsync(sid,monthStart,monthEnd)>=2)return ToolResponse.Fail("invalid_request","This student has reached the conservative limit of two reschedules this month.");
            var mentor=DataStore.Str(s,"mentor_id");
            var collision=Sessions.Select(x=>DataStore.Obj(x!)).Where(x=>DataStore.Str(x,"session_id")!=sessionId && DataStore.Str(x,"mentor_id")==mentor && DataStore.Str(x,"status")=="scheduled")
                .Any(x => { var otherStart=ParseTimestamp(DataStore.Str(x,"start")); var duration=x["duration_min"]?.GetValue<int>()??45; return target < otherStart.AddMinutes(duration) && target.AddMinutes(s["duration_min"]!.GetValue<int>()) > otherStart; });
            if(collision)return ToolResponse.Fail("invalid_request","The mentor is unavailable at that time.");
            var updatedStart=target.ToString("yyyy-MM-dd'T'HH:mm:sszzz",CultureInfo.InvariantCulture);
            await log.AppendAsync(new { action="reschedule_session",session_id=sessionId,student_id=sid,caller_id=r.CallerId,created_at=db.Now.ToString("O"),new_datetime=updatedStart });
            s["start"]=updatedStart;
            return ToolResponse.Success(new { session=new { session_id=sessionId,student_id=sid,type=DataStore.Str(s,"type"),mentor_name=DataStore.Str(s,"mentor_name"),start=DataStore.Str(s,"start"),duration_min=s["duration_min"]!.GetValue<int>(),status=DataStore.Str(s,"status"),summary=DataStore.NullableStr(s,"summary_for_family") } });
        });
    }
    private async Task<ToolResponse> Escalate(ToolRequest r,string id,string reason,string summary)
    {
        if(id==""||reason==""||summary=="")return ToolResponse.Fail("invalid_request","student_id, reason and summary are required.");var c=CheckStudent(r,id);if(!c.Ok)return c;
        if(summary.Length>2000)return ToolResponse.Fail("invalid_request","summary must be 2,000 characters or fewer.");
        var coach=DataStore.Str(Student(id)!,"coach_id");var taskId="T-"+Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var task=new { task_id=taskId,student_id=id,coach_id=coach,reason };
        await log.AppendAsync(new { action="escalate_to_coach",task_id=taskId,student_id=id,coach_id=coach,reason,summary,caller_id=r.CallerId,created_at=db.Now.ToString("O") });
        return ToolResponse.Success(new { task });
    }
    private async Task<ToolResponse> Feedback(ToolRequest r,string id,string text)
    {
        if(id==""||text=="")return ToolResponse.Fail("invalid_request","student_id and text are required.");var c=CheckStudent(r,id);if(!c.Ok)return c;
        if(text.Length>2000)return ToolResponse.Fail("invalid_request","text must be 2,000 characters or fewer.");var feedbackId="FB-"+Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await log.AppendAsync(new { action="log_feedback",feedback_id=feedbackId,student_id=id,text,caller_id=r.CallerId,created_at=db.Now.ToString("O") });
        return ToolResponse.Success(new { feedback=new { feedback_id=feedbackId,student_id=id } });
    }
    private static DateTimeOffset ParseTimestamp(string value) => DateTimeOffset.Parse(value,CultureInfo.InvariantCulture,DateTimeStyles.None);
    private static bool TryDate(string? value,out DateOnly? date) { date=null;if(string.IsNullOrWhiteSpace(value))return true;if(DateOnly.TryParseExact(value,DateFormats,CultureInfo.InvariantCulture,DateTimeStyles.None,out var d)){date=d;return true;}return false; }
    private static string NormalizeDate(string value) { TryDate(value,out var d);return d?.ToString("yyyy-MM-dd")??value; }
    private static HashSet<string> Tokenize(string value)=>Regex.Matches(value.ToLowerInvariant(),"[a-z0-9]{2,}").Cast<Match>().Select(m=>m.Value).ToHashSet();
    private static int Score(HashSet<string> q,HashSet<string> d)=>q.Count==0?0:q.Intersect(d).Count()*10 + (q.IsSubsetOf(d)?20:0);
}

public static class ToolCatalog
{
    public static readonly object[] All = [
        new { name="list_students",description="List only the students linked to the authenticated teen, parent or coach. Optionally filter by a student's name; never use this tool to search outside the caller's relationships.",parameters=new { type="object",properties=new { name=new { type="string",description="Optional case-insensitive student-name filter." } },additionalProperties=false } },
        new { name="get_roadmap",description="Retrieve the goals and milestones for one student. Call only when the caller is that teen, one of their parents, or their assigned coach.",parameters=new { type="object",properties=new { student_id=new { type="string" } },@required=new[]{"student_id"},additionalProperties=false } },
        new { name="list_sessions",description="List a student's sessions in chronological order. Use status='upcoming' for future scheduled sessions, 'past' for historical/completed/cancelled sessions, or omit status for all. Internal coach-only notes are never returned.",parameters=new { type="object",properties=new { student_id=new { type="string" },status=new { type="string",@enum=new[]{"upcoming","past"} } },@required=new[]{"student_id"},additionalProperties=false } },
        new { name="get_progress",description="Retrieve dated progress entries for an authorised student. from and to are optional inclusive boundaries; dates accept YYYY-MM-DD or DD/MM/YYYY.",parameters=new { type="object",properties=new { student_id=new { type="string" },@from=new { type="string" },@to=new { type="string" } },@required=new[]{"student_id"},additionalProperties=false } },
        new { name="search_faqs",description="Search FAQs visible to this caller. If equally relevant entries conflict, returns needs_clarification; do not present an uncertain policy as fact.",parameters=new { type="object",properties=new { query=new { type="string" } },@required=new[]{"query"},additionalProperties=false } },
        new { name="reschedule_session",description="Reschedule an existing future scheduled session belonging to an authorised student. Requires an ISO-8601 timestamp with timezone, at least 24 hours' notice, no winter-break date, no mentor conflict, and no more than two reschedules per student per month. This deliberately applies the stricter of conflicting FAQ policies.",parameters=new { type="object",properties=new { session_id=new { type="string" },new_datetime=new { type="string",format="date-time" } },@required=new[]{"session_id","new_datetime"},additionalProperties=false } },
        new { name="escalate_to_coach",description="Create a logged task for the student's assigned coach. Use for matters requiring human follow-up; this tool does not send a message or notify anyone.",parameters=new { type="object",properties=new { student_id=new { type="string" },reason=new { type="string" },summary=new { type="string",maxLength=2000 } },@required=new[]{"student_id","reason","summary"},additionalProperties=false } },
        new { name="log_feedback",description="Record feedback or a complaint associated with an authorised student. This stores feedback only; it does not send a message or notify anyone.",parameters=new { type="object",properties=new { student_id=new { type="string" },text=new { type="string",maxLength=2000 } },@required=new[]{"student_id","text"},additionalProperties=false } }
    ];
}
