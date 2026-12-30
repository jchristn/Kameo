namespace Kameo.Core
{
    using System.Collections.Generic;

    /// <summary>One <c>/usr/bin/security</c> invocation that stores a password. Contains a secret; never log it.</summary>
    internal sealed class KeychainWriteCommand
    {
        internal KeychainWriteCommand(IReadOnlyList<string> arguments, string? inputLine)
        {
            Arguments = arguments;
            InputLine = inputLine;
        }

        /// <summary>The process arguments.</summary>
        internal IReadOnlyList<string> Arguments { get; }

        /// <summary>The line to send on standard input, or null when the arguments hold the whole command.</summary>
        internal string? InputLine { get; }
    }
}
