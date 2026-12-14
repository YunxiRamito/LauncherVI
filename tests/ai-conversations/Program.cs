using System.Text;
using LauncherVI.Ai;

if (args is not [string directory] || !Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any())
    throw new ArgumentException("Pass the path to an existing, empty directory on the project's disk.");

const string configuredKey = "configured-key-value";
const string excerpt = "private diagnostic example";
var logTurn = AiConversationStore.ProjectTurn([
    new() { Role = "user", Content = "diagnose", Attachments = [new("sample.log", "text/plain", Encoding.UTF8.GetBytes(excerpt), false)] },
    new() { Role = "assistant", Content = "Result: " + excerpt }
], 0, null);
Require(logTurn.Length == 2 && logTurn[0].Text.Contains("sample.log") && logTurn.All(m => !m.Text.Contains(excerpt)),
    "chat history stores a log reference but omits the attachment and verbatim echo");
AiSavedChatMessage[] turn = AiConversationStore.ProjectTurn([
    new() { Role = "user", Content = $"Please help with {configuredKey}\nBearer paste-example-token" },
    new() { Role = "assistant", Content = "intermediate thought", ToolCalls = [new("id", "read", "{raw-arguments}")] },
    new() { Role = "tool", ToolName = "read", ToolCallId = "id", Content = "raw tool response" },
    new() { Role = "assistant", Content = "The configuration is valid. raw tool response {\"api_key\":\"pasted-key\"}[[launcher-actions]]{" + "raw-action-payload" + "}[[/launcher-actions]]" }
], 0, configuredKey);
Require(turn.Length == 2 && turn[0].Role == AiSavedChatRole.User && turn[1].Role == AiSavedChatRole.Assistant,
    "projection keeps a complete user and final assistant pair");
Require(turn[0].Text == "Please help with [REDACTED]\n[REDACTED]" && !turn[1].Text.Contains("pasted-key") && !turn[1].Text.Contains("raw tool response") && !turn[1].Text.Contains("raw-action-payload"),
    "credentials and verbatim tool payloads are scrubbed");
Require(turn.All(m => m.ToChatMessage() is { ToolCalls: null, ToolCallId: null, ToolName: null }), "replayed messages contain no tool fields");
Require(AiConversationStore.ProjectTurn([new() { Role = "user", Content = "unfinished" }], 0, null).Length == 0,
    "unfinished turns are skipped");

var store = new AiConversationStore(directory);
Guid officialId = Guid.NewGuid();
Guid otherOfficialId = Guid.NewGuid();
Guid customId = Guid.NewGuid();
Require(store.AppendTurn(AiServiceMode.Official, officialId, turn), "first official turn saved");
Require(store.AppendTurn(AiServiceMode.Official, otherOfficialId, turn), "second official turn saved");
Require(store.AppendTurn(AiServiceMode.Custom, customId, turn), "custom turn saved");
var reopened = new AiConversationStore(directory);
Require(reopened.List(AiServiceMode.Official).Count == 2 && reopened.List(AiServiceMode.Custom).Single().Id == customId,
    "modes remain isolated after reopening");
Require(reopened.Find(AiServiceMode.Custom, officialId) is null, "official ID cannot resolve in custom mode");

string officialPath = Path.Combine(directory, "official.dat");
string customPath = Path.Combine(directory, "custom.dat");
byte[] ciphertext = File.ReadAllBytes(officialPath);
Require(!Encoding.UTF8.GetString(ciphertext).Contains("Please help"), "transcript is encrypted on disk");
byte[] customCiphertext = File.ReadAllBytes(customPath);
File.WriteAllBytes(customPath, ciphertext);
try
{
    try
    {
        _ = reopened.List(AiServiceMode.Custom);
        throw new Exception("Swapped official ciphertext loaded in custom mode.");
    }
    catch (InvalidDataException) { }
}
finally { File.WriteAllBytes(customPath, customCiphertext); }

Require(reopened.SetPinned(AiServiceMode.Official, officialId, true), "pin saved");
Require(store.List(AiServiceMode.Official).First() is { IsPinned: true } pin && pin.Id == officialId, "pin sorts first after reopening");
Require(reopened.SetPinned(AiServiceMode.Official, officialId, false) && store.Find(AiServiceMode.Official, officialId) is { IsPinned: false },
    "unpin survives reopening");
for (int i = 0; i < AiConversationStore.MaxTurnsPerSession; i++)
    Require(store.AppendTurn(AiServiceMode.Official, officialId, turn), "append to existing session");
Require(store.Find(AiServiceMode.Official, officialId)?.Messages.Length == 2 * AiConversationStore.MaxTurnsPerSession,
    "retention trims complete oldest turns");
for (int i = 0; i < AiConversationStore.MaxSessionsPerMode - 2; i++)
    Require(store.AppendTurn(AiServiceMode.Official, Guid.NewGuid(), turn), "fill official capacity");
Require(!store.AppendTurn(AiServiceMode.Official, Guid.NewGuid(), turn) && store.Find(AiServiceMode.Official, officialId) is not null,
    "a full mode preserves existing history");

reopened.Delete(AiServiceMode.Official, officialId);
Require(store.Find(AiServiceMode.Official, officialId) is null, "deletion survives reopening");
Require(store.Find(AiServiceMode.Custom, customId) is not null, "official deletion leaves custom records alone");
reopened.Delete(AiServiceMode.Custom, customId);
Require(!File.Exists(customPath), "deleting the last session removes its mode's file");
Require(Directory.EnumerateFiles(directory).Select(Path.GetFileName).SequenceEqual(new[] { "official.dat" }),
    "save and delete leave no staging or backup files");
var noticePath = Path.Combine(directory, "notices");
var notices = new AiNoticeStore(noticePath);
Require(!notices.HasAccepted(null) && !notices.TryAccept(0) && !notices.HasAccepted(101), "no implicit guest or account acknowledgement");
Require(notices.TryAccept(101) && notices.TryAccept(101), "repeated acknowledgement is idempotent");
var afterRestart = new AiNoticeStore(noticePath);
Require(afterRestart.HasAccepted(101) && !afterRestart.HasAccepted(202), "acknowledgement persists only for the original account");
Require(afterRestart.TryAccept(202) && notices.HasAccepted(101) && notices.HasAccepted(202), "switching accounts retains both acknowledgements");
Require(!new AiNoticeStore(officialPath).TryAccept(101), "unwritable notice store fails gracefully");
Console.WriteLine("Conversation history and notice checks passed.");

static void Require(bool condition, string label)
{
    if (!condition) throw new Exception(label);
}
