using System;
using System.Linq;
using System.Text.Json;

namespace LauncherVI;

internal sealed partial class BetterRadioBridge
{
    private sealed record Receipt(string Status, string State, string PlannedState, string Service,
        bool Allowed, string Plan, long Music, long Fonts);

    private static string? SuccessStatus(string action) => action switch
    {
        "status" => "inspected",
        "install" => "installed",
        "repair" => "repaired",
        "enable" => "enabled",
        "disable" => "disabled",
        "uninstall" => "uninstalled",
        "recover" => "recovered",
        _ => null
    };

    private static bool IsState(string state) =>
        state is "absent" or "enabled" or "disabled" or "incomplete" or "interrupted";

    private static bool CanPrepare(Preview p) =>
        p.PlannedState == "enabled" && p.Action is "install" or "repair" or "enable";

    private static bool ValidChange(Preview p)
    {
        if (CanPrepare(p))
        {
            if (p.Service is not ("ready" or "missing")) return false;
        }
        else if (p.MusicBytes != 0 || p.FontsBytes != 0) return false;

        return (p.Action, p.State, p.PlannedState) switch
        {
            ("install", "absent" or "enabled", "enabled") => true,
            ("enable", "disabled" or "enabled", "enabled") => true,
            ("disable", "enabled" or "disabled", "disabled") => true,
            ("repair", "enabled", "enabled") => true,
            ("repair", "disabled" or "incomplete", "disabled") => true,
            ("uninstall", "absent" or "enabled" or "disabled" or "incomplete", "absent") => true,
            ("recover", "interrupted", "enabled" or "disabled" or "absent" or "incomplete") => true,
            _ => false
        };
    }

    internal static bool ValidApproval(Preview preview, Approval approval)
    {
        if (!ValidChange(preview)) return false;
        if (approval.MusicZip == null && approval.FontsZip == null)
            return !approval.DownloadConsent || CanPrepare(preview);

        return CanPrepare(preview) && !approval.DownloadConsent &&
            LocalPath(approval.MusicZip) && LocalPath(approval.FontsZip) &&
            !string.Equals(approval.MusicZip, approval.FontsZip, StringComparison.OrdinalIgnoreCase);
    }

    private static Receipt? ReadReceipt(Target build, string operation, string action, int exitCode, string json)
    {
        if (Match(build) is not { } info || !ValidDirectory(build) || SuccessStatus(action) == null ||
            (operation != action && (operation != "probe" || action == "status"))) return null;

        Receipt? receipt = null;
        bool valid = CheckJson(json, root =>
        {
            string edition = Text(root, "edition");
            bool prepared = root.GetProperty("sharedPrepared").GetBoolean();
            if (Text(root, "version") != ToolVersion || Text(root, "operation") != operation ||
                Text(root, "action") != action || root.GetProperty("code").GetInt32() != exitCode ||
                root.GetProperty("runtimeVerified").GetBoolean() ||
                (prepared && (operation is "status" or "probe" or "disable" or "uninstall" or "recover" ||
                    Text(root, "plannedState") != "enabled")) ||
                (edition != info.Edition && (exitCode == 0 || edition.Length != 0))) return false;

            receipt = new Receipt(Text(root, "status"), Text(root, "state"), Text(root, "plannedState"),
                Text(root, "service"), root.GetProperty("allowed").GetBoolean(), Text(root, "plan"),
                root.GetProperty("musicBytes").GetInt64(), root.GetProperty("fontsBytes").GetInt64());
            return !string.IsNullOrWhiteSpace(receipt.Status) && receipt.Music is >= 0 and <= MusicBytes &&
                receipt.Fonts is >= 0 and <= FontsBytes &&
                (exitCode != 0 || (IsState(receipt.State) && !string.IsNullOrWhiteSpace(receipt.Service) &&
                    receipt.Service.Length <= 64 && receipt.Service.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')));
        });
        return valid ? receipt : null;
    }

    // The digest never leaves the bridge. Each confirmation owns a single in-memory plan.
    private sealed record Plan(Preview Preview, string Digest);

    private static Plan? CreatePlan(Target build, string action, Receipt? receipt)
    {
        if (receipt is not { Status: "ready", Allowed: true, Plan.Length: 64 } ||
            !receipt.Plan.All(char.IsAsciiHexDigitUpper)) return null;

        var preview = new Preview(build, action, receipt.State, receipt.PlannedState, receipt.Service,
            receipt.Music, receipt.Fonts);
        return ValidChange(preview) ? new Plan(preview, receipt.Plan) : null;
    }

    internal static Preview? ParseProbe(Target build, string action, int exitCode, string json) =>
        exitCode == 0 ? CreatePlan(build, action, ReadReceipt(build, "probe", action, exitCode, json))?.Preview : null;

    internal static Result ParseResult(Target build, string operation, string action, int exitCode,
        string json, Preview? preview = null)
    {
        var invalid = new Result(build, action, "recheck");
        var receipt = ReadReceipt(build, operation, action, exitCode, json);
        if (receipt == null) return invalid;

        if (exitCode != 0)
            return exitCode is >= 10 and <= 17
                ? new Result(build, action, "needs_attention")
                {
                    ExitCode = exitCode,
                    ViseReviewRequired = exitCode == 12 && receipt.Status == "vise_review_required",
                }
                : invalid;

        if (receipt.Allowed || receipt.Plan.Length != 0 || operation != action) return invalid;
        if (operation == "status")
        {
            if (receipt.Status != "inspected" || receipt.PlannedState.Length != 0) return invalid;
        }
        else if (preview == null || preview.Build != build || preview.Action != action ||
            !ValidChange(preview) || receipt.State != preview.PlannedState ||
            receipt.PlannedState != preview.PlannedState ||
            (receipt.Status != SuccessStatus(action) && receipt.Status != "unchanged") ||
            (CanPrepare(preview) && receipt.Service != "ready"))
        {
            return invalid;
        }
        return new Result(build, action, receipt.Status, receipt.State, receipt.Service);
    }
}
