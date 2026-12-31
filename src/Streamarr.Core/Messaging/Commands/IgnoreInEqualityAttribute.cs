using System;

namespace Streamarr.Core.Messaging.Commands
{
    // For properties that change how a command runs but not what it does, so two commands that differ
    // only in these are still recognised as duplicates.
    [AttributeUsage(AttributeTargets.Property)]
    public class IgnoreInEqualityAttribute : Attribute
    {
    }
}
