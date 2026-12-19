using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

public sealed class ToolApiTests : IClassFixture<TestApiFactory>
{
    private readonly HttpClient _client;
    public ToolApiTests(TestApiFactory factory) { _client=factory.CreateClient(); }
    private async Task<JsonDocument> Call(string tool,string caller,string role,object args)
    {
        var response=await _client.PostAsJsonAsync($"/tools/{tool}",new { caller_id=caller,role,args });
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
    private async Task Reset() => await _client.PostAsync("/reset",null);
    private static bool Ok(JsonDocument d)=>d.RootElement.GetProperty("ok").GetBoolean();

    [Fact] public async Task Catalog_ExposesEightTools() { var d=await _client.GetFromJsonAsync<JsonDocument>("/tools"); Assert.Equal(8,d!.RootElement.GetArrayLength()); }
    [Fact] public async Task Parent_SeesLinkedStudentOnly() { var d=await Call("list_students","P004","parent",new{}); Assert.True(Ok(d)); Assert.Equal(2,d.RootElement.GetProperty("data").GetProperty("students").GetArrayLength()); }
    [Fact] public async Task Parent_CannotReadUnlinkedStudent() { var d=await Call("get_roadmap","P001","parent",new{student_id="ST002"}); Assert.False(Ok(d)); Assert.Equal("forbidden",d.RootElement.GetProperty("error").GetProperty("code").GetString()); }
    [Fact] public async Task Teen_CannotImpersonateAnotherTeen() { var d=await Call("get_progress","ST001","teen",new{student_id="ST002"}); Assert.False(Ok(d)); }
    [Fact] public async Task Coach_CanReadAssignedStudent() { var d=await Call("get_roadmap","C02","coach",new{student_id="ST003"}); Assert.True(Ok(d)); }
    [Fact] public async Task Coach_CannotReadUnassignedStudent() { var d=await Call("get_roadmap","C01","coach",new{student_id="ST003"}); Assert.False(Ok(d)); }
    [Fact] public async Task UnknownCallerIsDenied() { var d=await Call("list_students","P999","parent",new{}); Assert.False(Ok(d)); }
    [Fact] public async Task InvalidRoleIsRejected() { var d=await Call("list_students","P001","admin",new{}); Assert.False(Ok(d)); }
    [Fact] public async Task StudentFilterIsCaseInsensitive() { var d=await Call("list_students","P001","parent",new{name="ishaan"}); Assert.Equal(1,d.RootElement.GetProperty("data").GetProperty("students").GetArrayLength()); }
    [Fact] public async Task Roadmap_ReturnsGoals() { var d=await Call("get_roadmap","ST001","teen",new{student_id="ST001"}); Assert.True(Ok(d)); Assert.True(d.RootElement.GetProperty("data").GetProperty("goals").GetArrayLength()>0); }
    [Fact] public async Task MissingRoadmapIsNotFound() { var d=await Call("get_roadmap","ST015","teen",new{student_id="ST015"}); Assert.False(Ok(d)); Assert.Equal("not_found",d.RootElement.GetProperty("error").GetProperty("code").GetString()); }
    [Fact] public async Task UpcomingSessionsAreSorted() { var d=await Call("list_sessions","ST001","teen",new{student_id="ST001",status="upcoming"}); var a=d.RootElement.GetProperty("data").GetProperty("sessions"); Assert.True(a.GetArrayLength()>0); Assert.Equal("S001",a[0].GetProperty("session_id").GetString()); }
    [Fact] public async Task SensitiveInternalNoteIsNotReturnedToFamily() { var d=await Call("list_sessions","ST008","teen",new{student_id="ST008"}); Assert.DoesNotContain("parents have been arguing",d.RootElement.GetRawText()); }
    [Fact] public async Task DuplicateRefundPolicyNeedsClarification() { var d=await Call("search_faqs","ST004","teen",new{query="What is the refund policy?"}); Assert.False(Ok(d)); Assert.Equal("needs_clarification",d.RootElement.GetProperty("error").GetProperty("code").GetString()); }
    [Fact] public async Task SessionOutputNeverContainsInternalNotes() { var d=await Call("list_sessions","ST003","teen",new{student_id="ST003"}); Assert.DoesNotContain("internal_note",d.RootElement.GetRawText()); Assert.DoesNotContain("phone numbers",d.RootElement.GetRawText()); }
    [Fact] public async Task DuplicateSessionIdIsDeduplicated() { var d=await Call("list_sessions","ST012","teen",new{student_id="ST012"}); var a=d.RootElement.GetProperty("data").GetProperty("sessions"); Assert.Equal(1,a.EnumerateArray().Count(x=>x.GetProperty("session_id").GetString()=="S057")); }
    [Fact] public async Task InvalidSessionStatusRejected() { var d=await Call("list_sessions","ST001","teen",new{student_id="ST001",status="cancelled"}); Assert.False(Ok(d)); }
    [Fact] public async Task ProgressNormalisesMixedDateFormats() { var d=await Call("get_progress","ST001","teen",new{student_id="ST001"}); Assert.True(Ok(d)); }
    [Fact] public async Task ProgressRangeIsInclusive() { var d=await Call("get_progress","P012","parent",new{student_id="ST012",@from="2026-12-05",@to="2026-12-10"}); var a=d.RootElement.GetProperty("data").GetProperty("entries"); Assert.Equal(2,a.GetArrayLength()); }
    [Fact] public async Task InvalidProgressRangeRejected() { var d=await Call("get_progress","ST001","teen",new{student_id="ST001",@from="2026-12-10",@to="2026-12-01"}); Assert.False(Ok(d)); }
    [Fact] public async Task FaqReturnsRelevantAnswer() { var d=await Call("search_faqs","ST004","teen",new{query="how long is a mentor session"}); Assert.True(Ok(d)); Assert.Equal("F004",d.RootElement.GetProperty("data").GetProperty("results")[0].GetProperty("faq_id").GetString()); }
    [Fact] public async Task FaqDoesNotExposeInternalOnlyContentToTeen() { var d=await Call("search_faqs","ST004","teen",new{query="escalation SLA"}); Assert.False(Ok(d)); }
    [Fact] public async Task FaqConflictingPolicyNeedsClarification() { var d=await Call("search_faqs","ST004","teen",new{query="How do I reschedule a session?"}); Assert.False(Ok(d)); Assert.Equal("needs_clarification",d.RootElement.GetProperty("error").GetProperty("code").GetString()); }
    [Fact] public async Task Reschedule_ChangesSessionAndPersistsToLaterRead() { await Reset(); var d=await Call("reschedule_session","P014","parent",new{session_id="S005",new_datetime="2026-12-28T17:30:00+05:30"}); Assert.True(Ok(d)); var later=await Call("list_sessions","ST014","teen",new{student_id="ST014"}); Assert.Contains("2026-12-28T17:30:00",later.RootElement.GetRawText()); }
    [Fact] public async Task Reschedule_RejectsUnauthorisedCaller() { await Reset(); var d=await Call("reschedule_session","P001","parent",new{session_id="S005",new_datetime="2026-12-28T17:30:00+05:30"}); Assert.False(Ok(d)); }
    [Fact] public async Task Reschedule_RejectsPastSession() { await Reset(); var d=await Call("reschedule_session","ST001","teen",new{session_id="S013",new_datetime="2026-12-28T17:30:00+05:30"}); Assert.False(Ok(d)); }
    [Fact] public async Task Reschedule_RequiresTimezone() { var d=await Call("reschedule_session","P014","parent",new{session_id="S005",new_datetime="2026-12-28T17:30:00"}); Assert.False(Ok(d)); }
    [Fact] public async Task Reschedule_Enforces24HourNotice() { var d=await Call("reschedule_session","P014","parent",new{session_id="S005",new_datetime="2026-12-21T12:00:00+05:30"}); Assert.False(Ok(d)); }
    [Fact] public async Task Reschedule_RejectsWinterBreak() { var d=await Call("reschedule_session","P014","parent",new{session_id="S005",new_datetime="2027-01-02T17:30:00+05:30"}); Assert.False(Ok(d)); }
    [Fact] public async Task Reschedule_RejectsMentorOverlap() { var d=await Call("reschedule_session","P014","parent",new{session_id="S005",new_datetime="2026-12-29T18:00:00+05:30"}); Assert.False(Ok(d)); }
    [Fact] public async Task Reschedule_EnforcesMonthlyLimit() { await Reset(); var first=await Call("reschedule_session","P014","parent",new{session_id="S005",new_datetime="2026-12-28T17:30:00+05:30"}); Assert.True(Ok(first)); var second=await Call("reschedule_session","P014","parent",new{session_id="S067",new_datetime="2026-12-27T18:30:00+05:30"}); Assert.True(Ok(second)); var third=await Call("reschedule_session","P014","parent",new{session_id="S005",new_datetime="2026-12-28T19:00:00+05:30"}); Assert.False(Ok(third)); }
    [Fact] public async Task Reschedule_RejectsNonScheduledSession() { var d=await Call("reschedule_session","ST001","teen",new{session_id="S013",new_datetime="2026-12-28T17:30:00+05:30"}); Assert.False(Ok(d)); }
    [Fact] public async Task EscalationCreatesTaskForAssignedCoach() { var d=await Call("escalate_to_coach","P009","parent",new{student_id="ST009",reason="mentor_change",summary="Please review."}); Assert.True(Ok(d)); Assert.Equal("C02",d.RootElement.GetProperty("data").GetProperty("task").GetProperty("coach_id").GetString()); }
    [Fact] public async Task EscalationRejectsUnauthorisedStudent() { var d=await Call("escalate_to_coach","P001","parent",new{student_id="ST009",reason="support",summary="Please review."}); Assert.False(Ok(d)); }
    [Fact] public async Task FeedbackCanBeLogged() { var d=await Call("log_feedback","ST010","teen",new{student_id="ST010",text="Workshop feedback."}); Assert.True(Ok(d)); Assert.StartsWith("FB-",d.RootElement.GetProperty("data").GetProperty("feedback").GetProperty("feedback_id").GetString()); }
    [Fact] public async Task FeedbackRejectsUnauthorisedStudent() { var d=await Call("log_feedback","ST001","teen",new{student_id="ST002",text="Not mine."}); Assert.False(Ok(d)); }
    [Fact] public async Task FeedbackRejectsOversizedText() { var d=await Call("log_feedback","ST001","teen",new{student_id="ST001",text=new string('x',2001)}); Assert.False(Ok(d)); }
    [Fact] public async Task UnknownToolReturnsNotFound() { var d=await Call("does_not_exist","ST001","teen",new{}); Assert.False(Ok(d)); }
    [Fact] public async Task ResetEndpointSucceeds() { var r=await _client.PostAsync("/reset",null); Assert.Equal(HttpStatusCode.OK,r.StatusCode); }
}

public sealed class TestApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var contentRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Alcovia.Tools.Api"));
        builder.UseContentRoot(contentRoot);
    }
}
