using SteamLuaManager.Services;

namespace SteamLuaManager.ViewModels;

internal static class HubcapAcquisitionPresentation
{
    internal static async Task<bool> ConfirmAsync(
        IDialogService dialogs, HubcapCatalogGame game, HubcapAcquisitionPrompt prompt, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || prompt.Allowance.State == HubcapAllowanceState.Denied)
            return false;

        string message;
        if (prompt.Stage == HubcapConfirmationStage.UnknownAllowanceSecond)
        {
            if (prompt.Allowance.State != HubcapAllowanceState.Unknown) return false;
            message = L.Get("Ruku_HubcapAllowanceSecondConfirm", game.Name, game.AppId);
        }
        else if (prompt.Stage == HubcapConfirmationStage.Initial)
        {
            if (prompt.Allowance.State == HubcapAllowanceState.Known)
            {
                if (!prompt.Allowance.Remaining.HasValue) return false;
                var allowance = L.Get("Ruku_HubcapAllowanceKnown", prompt.Allowance.Remaining.Value,
                    prompt.Allowance.ObservedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                message = L.Get("Ruku_HubcapAcquireConfirmKnown", game.Name, game.AppId, allowance);
            }
            else
            {
                message = L.Get("Ruku_HubcapAcquireConfirmUnknown", game.Name, game.AppId,
                    L.Get("Ruku_HubcapAllowanceUnknownWarning"));
            }
        }
        else
        {
            return false;
        }

        var confirmed = await dialogs.ShowConfirmAsync(
            L.Get("Ruku_HubcapAcquireTitle"), message,
            L.Get("Ruku_HubcapAcquireConfirmButton"), L.Get("Common_Cancel"));
        return confirmed && !cancellationToken.IsCancellationRequested;
    }

    internal static string Format(HubcapAcquisitionResult result, string gameName, bool isUpdate = false)
    {
        var key = result.Status switch
        {
            HubcapAcquisitionStatus.Success => isUpdate ? "Home_HubcapUpdateSucceeded" : "Ruku_HubcapAcquisitionSuccess",
            HubcapAcquisitionStatus.AlreadyInProgress => "Ruku_HubcapAcquisitionAlreadyInProgress",
            HubcapAcquisitionStatus.InvalidSelection => "Ruku_HubcapAcquisitionInvalidSelection",
            HubcapAcquisitionStatus.MissingCredential => "Ruku_HubcapMissingCredential",
            HubcapAcquisitionStatus.CredentialUnavailable => "Ruku_HubcapCredentialUnavailable",
            HubcapAcquisitionStatus.AuthenticationFailed => "Ruku_HubcapAuthenticationFailed",
            HubcapAcquisitionStatus.RateLimited => "Ruku_HubcapRateLimited",
            HubcapAcquisitionStatus.AllowanceDenied => "Ruku_HubcapAllowanceDenied",
            HubcapAcquisitionStatus.Cancelled => "Ruku_HubcapAcquisitionCancelled",
            HubcapAcquisitionStatus.CredentialChanged => "Ruku_HubcapCredentialChanged",
            HubcapAcquisitionStatus.RedirectRejected => "Ruku_HubcapRedirectRejected",
            HubcapAcquisitionStatus.ImportFailed => "Ruku_HubcapAcquisitionImportFailed",
            _ => "Ruku_HubcapAcquisitionUnavailable"
        };
        var lines = new List<string> { L.Get(key, gameName) };
        if (result.RetryAt is { } retryAt)
            lines.Add(L.Get("Ruku_HubcapAcquisitionRetryAt", retryAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        if (result.Attempted && result.Status != HubcapAcquisitionStatus.Success)
            lines.Add(L.Get("Ruku_HubcapAllowanceMayBeConsumed"));

        if (result.ImportResult is { } import && import.Status != HubcapPackageImportStatus.Success)
        {
            var importKey = import.Status switch
            {
                HubcapPackageImportStatus.InvalidPackage => "Ruku_HubcapImportInvalidPackage",
                HubcapPackageImportStatus.Collision => "Ruku_HubcapImportCollision",
                HubcapPackageImportStatus.ApplyFailed => "Ruku_HubcapImportApplyFailed",
                HubcapPackageImportStatus.BaselineFailed => "Ruku_HubcapImportBaselineFailed",
                HubcapPackageImportStatus.UpdateTargetUnavailable => "Home_HubcapUpdateTargetUnavailable",
                HubcapPackageImportStatus.LocalLuaChanged => "Home_HubcapUpdateLocalLuaChanged",
                HubcapPackageImportStatus.BackupFailed => "Home_HubcapUpdateBackupFailed",
                HubcapPackageImportStatus.Cancelled => "Ruku_HubcapImportCancelled",
                _ => "Ruku_HubcapAcquisitionImportFailed"
            };
            lines.Add(L.Get(importKey));
            if (!string.IsNullOrWhiteSpace(import.RecoveryDirectory))
                lines.Add(L.Get("Ruku_HubcapImportRecoveryDirectory", import.RecoveryDirectory));
            if (import.AppliedFiles.Count > 0)
                lines.Add(L.Get("Ruku_HubcapImportAppliedPaths", string.Join(Environment.NewLine, import.AppliedFiles)));
            if (import.FailedFiles.Count > 0)
                lines.Add(L.Get("Ruku_HubcapImportFailedPaths", string.Join(Environment.NewLine, import.FailedFiles)));
            if (import.ConflictingFiles.Count > 0)
                lines.Add(L.Get("Ruku_HubcapImportConflictingPaths", string.Join(Environment.NewLine, import.ConflictingFiles)));
        }
        if (result.ImportResult?.LuaBackupPath is { } backupPath)
            lines.Add(L.Get("Home_HubcapUpdateBackupPath", backupPath));
        return string.Join(Environment.NewLine, lines);
    }
}
