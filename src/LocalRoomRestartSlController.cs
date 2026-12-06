using System;

namespace AiTeammate
{
    public enum LocalSlState
    {
        Idle = 0,
        ArmedConfirm = 1,
        Reloading = 2,
        NoSaveNotice = 3
    }

    /// <summary>
    /// Directive #5.266 Task 2.1:
    /// Pure offline-testable state machine for Built-in Local "Restart Room (SL)":
    /// - Strict mode isolation via CanShowOrTrigger(...)
    /// - 2-step click guard (Idle -> ArmedConfirm[2.5s] -> Reloading[15s timeout])
    /// - Safe "no entry save" notice (NoSaveNotice[2.0s]) without locking the button
    /// Zero hard dependency on Godot UI or native game state; logging uses BattleTraceRecorder.SafePrint.
    /// </summary>
    public static class LocalRoomRestartSlController
    {
        public const double ConfirmWindowSec = 2.5;
        public const double ReloadTimeoutSec = 15.0;
        public const double NoSaveNoticeSec = 2.0;

        public const string LabelIdle = "重开本房 (SL)";
        public const string LabelArmedConfirm = "确认重开本房? (再点)";
        public const string LabelReloading = "正在重开本房...";
        public const string LabelNoSave = "无可用入口存档";

        private static readonly object _sync = new object();
        private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private static LocalSlState _state = LocalSlState.Idle;
        private static double _armedExpireAtSec = 0.0;
        private static double _reloadingStartedAtSec = 0.0;
        private static double _noSaveExpireAtSec = 0.0;

        public static double NowSeconds()
        {
            return _clock.Elapsed.TotalSeconds;
        }

        public static LocalSlState State
        {
            get
            {
                lock (_sync)
                {
                    return _state;
                }
            }
        }

        public static bool CanShowOrTrigger(
            bool isLocalDuoActive,
            bool isObserverOnly,
            bool isHeadlessActive,
            bool isThirdPartyMultiControl,
            bool isRunInProgress)
        {
            return isLocalDuoActive
                && !isObserverOnly
                && !isHeadlessActive
                && !isThirdPartyMultiControl
                && isRunInProgress;
        }

        public static void ResetForTests()
        {
            lock (_sync)
            {
                _state = LocalSlState.Idle;
                _armedExpireAtSec = 0.0;
                _reloadingStartedAtSec = 0.0;
                _noSaveExpireAtSec = 0.0;
            }
        }

        public static bool Refresh(double nowSec)
        {
            bool expiredToIdle = false;
            lock (_sync)
            {
                expiredToIdle = RefreshLocked(nowSec);
            }
            return expiredToIdle;
        }

        private static bool RefreshLocked(double nowSec)
        {
            if (_state == LocalSlState.ArmedConfirm && nowSec >= _armedExpireAtSec)
            {
                _state = LocalSlState.Idle;
                _armedExpireAtSec = 0.0;
                return true;
            }
            if (_state == LocalSlState.NoSaveNotice && nowSec >= _noSaveExpireAtSec)
            {
                _state = LocalSlState.Idle;
                _noSaveExpireAtSec = 0.0;
                return true;
            }
            if (_state == LocalSlState.Reloading && nowSec >= (_reloadingStartedAtSec + ReloadTimeoutSec))
            {
                _state = LocalSlState.Idle;
                _reloadingStartedAtSec = 0.0;
                try
                {
                    BattleTraceRecorder.SafePrint("[AiTeammate][LocalSL] Reloading lock auto-unlocked after 15.0s timeout");
                }
                catch { }
                return true;
            }
            return false;
        }

        public static bool OnClick(
            double nowSec,
            bool canShowOrTrigger,
            bool hasValidSave,
            out string statusText,
            out bool shouldTriggerReload)
        {
            shouldTriggerReload = false;
            lock (_sync)
            {
                RefreshLocked(nowSec);

                if (!canShowOrTrigger)
                {
                    _state = LocalSlState.Idle;
                    _armedExpireAtSec = 0.0;
                    _noSaveExpireAtSec = 0.0;
                    statusText = LabelIdle;
                    return false;
                }

                if (_state == LocalSlState.Reloading)
                {
                    statusText = LabelReloading;
                    return false;
                }

                if (_state == LocalSlState.Idle || _state == LocalSlState.NoSaveNotice)
                {
                    _state = LocalSlState.ArmedConfirm;
                    _armedExpireAtSec = nowSec + ConfirmWindowSec;
                    _noSaveExpireAtSec = 0.0;
                    statusText = LabelArmedConfirm;
                    return true;
                }

                if (_state == LocalSlState.ArmedConfirm)
                {
                    _armedExpireAtSec = 0.0;
                    if (!hasValidSave)
                    {
                        _state = LocalSlState.NoSaveNotice;
                        _noSaveExpireAtSec = nowSec + NoSaveNoticeSec;
                        statusText = LabelNoSave;
                        return false;
                    }

                    _state = LocalSlState.Reloading;
                    _reloadingStartedAtSec = nowSec;
                    shouldTriggerReload = true;
                    statusText = LabelReloading;
                    return true;
                }

                statusText = LabelIdle;
                return false;
            }
        }

        public static string GetButtonText(double nowSec)
        {
            lock (_sync)
            {
                RefreshLocked(nowSec);
                if (_state == LocalSlState.ArmedConfirm) return LabelArmedConfirm;
                if (_state == LocalSlState.Reloading) return LabelReloading;
                if (_state == LocalSlState.NoSaveNotice) return LabelNoSave;
                return LabelIdle;
            }
        }

        public static bool IsButtonDisabled(double nowSec)
        {
            lock (_sync)
            {
                RefreshLocked(nowSec);
                return _state == LocalSlState.Reloading;
            }
        }

        public static void NotifyReloadCompleted()
        {
            lock (_sync)
            {
                _state = LocalSlState.Idle;
                _armedExpireAtSec = 0.0;
                _reloadingStartedAtSec = 0.0;
                _noSaveExpireAtSec = 0.0;
            }
            try
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalSL] Reload completed; controller reset to Idle");
            }
            catch { }
        }

        public static void NotifyReloadFailed(string reason)
        {
            lock (_sync)
            {
                _state = LocalSlState.Idle;
                _armedExpireAtSec = 0.0;
                _reloadingStartedAtSec = 0.0;
                _noSaveExpireAtSec = 0.0;
            }
            try
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalSL] Reload failed/unlocked reason=" + (reason ?? "unknown"));
            }
            catch { }
        }
    }
}
