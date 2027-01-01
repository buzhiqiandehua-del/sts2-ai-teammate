// The mod reads many members of the game that are not public. This attribute tells .NET to allow it: they are read directly
// and not by name, so a member that is gone after an update shows at once. The files of the game stay as they are.
using System;

[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("sts2")]

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute : Attribute
    {
        public IgnoresAccessChecksToAttribute(string assemblyName)
        {
            AssemblyName = assemblyName;
        }

        public string AssemblyName { get; }
    }
}
