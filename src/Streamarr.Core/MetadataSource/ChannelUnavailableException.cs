using System;

namespace Streamarr.Core.MetadataSource
{
    // The platform answered, but has nothing for this channel: it was deleted, suspended or emptied.
    public class ChannelUnavailableException : Exception
    {
        public ChannelUnavailableException(string message)
            : base(message)
        {
        }
    }
}
