// Minimal shim so upstream SpireHost / DrawKnowledge / SelectionCapture code compiles verbatim without SpireCoach UI/Entry.
using System;

namespace SpireCoach
{
    internal static class Entry
    {
        internal const string Id = "AiTeammate/SpireNet";
    }

    internal static class Settings
    {
        internal static volatile bool Enabled = false;
    }

    internal static class Guard
    {
        internal static volatile bool Off = false;

        internal static void Fine() { }

        internal static void Fine(string place) { }

        internal static void Failed(string place, Exception e) { }

        internal static bool Run(string name, Action action)
        {
            try
            {
                action();
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
