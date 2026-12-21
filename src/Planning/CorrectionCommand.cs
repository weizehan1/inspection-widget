using System;

namespace InspectionWidget.Planning
{
    public enum CorrectionActionKind
    {
        RecaptureInPlace = 0,
        UnmarkOnly = 1,
        UnmarkAndWithdraw = 2,
        RestoreWithdrawn = 3,
        SaveAsNew = 4
    }

    public sealed class CorrectionCommand
    {
        public CorrectionActionKind Action { get; set; }
        public string DeviceName { get; set; }
        public string TargetCaptureId { get; set; }
        public string ConfirmedFileName { get; set; }
        public bool KeepOriginalOnCancel { get; set; }

        public CorrectionCommand()
        {
            KeepOriginalOnCancel = true;
        }
    }

    public sealed class CorrectionResult
    {
        public bool Success { get; set; }
        public bool FrozenForReview { get; set; }
        public string Message { get; set; }
        public string Error { get; set; }
        public CaptureRecord UpdatedRecord { get; set; }
        public string AffectedPath { get; set; }
        public string WithdrawnBackupPath { get; set; }
    }
}
