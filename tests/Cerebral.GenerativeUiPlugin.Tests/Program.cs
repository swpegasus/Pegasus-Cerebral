using System.Text.Json;
using Cerebral.GenerativeUiPlugin;

var passed = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); passed++; }
const string valid = """{"schema":"pegasus.cerebral.generative-ui/1","viewId":"plan","revision":1,"title":"Choose a plan","components":[{"id":"pace","kind":"choice","text":"Pace","options":["Slow","Fast"]},{"id":"apply","kind":"stage-response","text":"Continue"}]}""";
void Reject(string value, string name)
{
    try { ViewDocument.Parse(value); }
    catch (Exception error) when (error is ArgumentException or JsonException) { passed++; return; }
    throw new Exception(name);
}
var document = ViewDocument.Parse(valid);
Check(document.Components.Count == 2, "valid native catalog");
Check(ViewDocument.TryReadMessage(ViewDocument.Fence + valid + "\n```", out _), "whole-message fence");
Check(!ViewDocument.TryReadMessage("prefix " + ViewDocument.Fence + valid + "\n```", out _), "no embedded instructions");
Check(!ViewDocument.TryReadMessage(ViewDocument.Fence + valid.Replace("\"revision\":1", "\"revision\":\"1\"") + "\n```", out _), "malformed type safely degrades");
Reject(valid.Replace("\"revision\":1", "\"revision\":1,\"revision\":2"), "duplicate key");
Reject(valid.Replace("\"revision\":1", "\"revision\":0"), "revision bound");
Reject(valid.Replace("\"title\":", "\"url\":\"https://example.com\",\"title\":"), "network property rejected");
Reject(valid.Replace("\"stage-response\"", "\"execute\""), "arbitrary action rejected");
Reject(valid.Replace("\"choice\"", "\"WebView\""), "unknown native type rejected");
Reject(valid.Replace("\"Fast\"", "\"Slow\""), "duplicate options");
Reject(valid.Replace("\"apply\"", "\"pace\""), "duplicate component");
Reject(valid.Replace("Choose a plan", "Choose\\u202Ea plan"), "bidi format control");
Reject(valid.Replace("Choose a plan", new string('x', 121)), "label bound");
Reject(new string(' ', ViewDocument.MaximumBytes + 1), "byte bound");
Reject(valid.Replace("\"components\":[", "\"components\":[" + string.Concat(Enumerable.Repeat("{\"id\":\"x\",\"kind\":\"text\",\"text\":\"x\"},", 48))), "component count bound");
var lifetime = new ViewLifetime();
lifetime.Reset("g1", "chat1");
Check(lifetime.Admit("g1", "chat1", "m1", valid, document), "first admission");
Check(lifetime.Admit("g1", "chat1", "m1", valid, document), "idempotent render");
Check(!lifetime.Admit("g1", "chat1", "m2", valid, document), "same revision different message");
Check(!lifetime.Admit("g1", "chat1", "m1", valid + " ", document), "same revision body conflict");
Check(!lifetime.Admit("g2", "chat1", "m1", valid, document), "generation isolation");
Check(!lifetime.Admit("g1", "chat2", "m1", valid, document), "chat isolation");
var nextBody = valid.Replace("\"revision\":1", "\"revision\":2");
var next = ViewDocument.Parse(nextBody);
Check(lifetime.Admit("g1", "chat1", "m2", nextBody, next), "revision update");
Check(!lifetime.IsCurrent("g1", "chat1", "m1", document), "old action invalidated");
Check(lifetime.IsCurrent("g1", "chat1", "m2", next), "latest action eligible");
Check(!lifetime.Admit("g1", "chat1", "m1", valid, document), "rollback refused");
for (var i = 0; i < 7; i++) Check(lifetime.Admit("g1", "chat1", "extra" + i, valid, document with { ViewId = "extra" + i }), "bounded admission");
Check(!lifetime.Admit("g1", "chat1", "overflow", valid, document with { ViewId = "overflow" }), "live view count cap");
lifetime.Reset("g2", "chat2");
Check(!lifetime.IsCurrent("g1", "chat1", "m2", next), "reset kills old actions");
Console.WriteLine($"PASS {passed} deterministic parser/lifetime unit checks. No desktop, Worker, model, network or end-to-end verification.");
