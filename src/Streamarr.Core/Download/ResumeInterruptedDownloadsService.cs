using System.Linq;
using NLog;
using Streamarr.Common.Instrumentation.Extensions;
using Streamarr.Core.Content;
using Streamarr.Core.Lifecycle;
using Streamarr.Core.Messaging.Commands;
using Streamarr.Core.Messaging.Events;

namespace Streamarr.Core.Download
{
    public class ResumeInterruptedDownloadsService : IHandle<ApplicationStartedEvent>
    {
        private readonly IContentService _contentService;
        private readonly IManageCommandQueue _commandQueue;
        private readonly Logger _logger;

        public ResumeInterruptedDownloadsService(IContentService contentService,
                                                 IManageCommandQueue commandQueue,
                                                 Logger logger)
        {
            _contentService = contentService;
            _commandQueue = commandQueue;
            _logger = logger;
        }

        public void Handle(ApplicationStartedEvent message)
        {
            ReleaseAbandonedContent();

            var interrupted = _contentService.GetAllRecording()
                .Concat(_contentService.GetAllDownloading())
                .ToList();

            if (interrupted.Count == 0)
            {
                return;
            }

            _logger.ProgressInfo("Resuming {0} interrupted download(s) after restart", interrupted.Count);

            foreach (var content in interrupted)
            {
                _commandQueue.Push(new DownloadContentCommand
                {
                    ContentId = content.Id,
                    IsResume = true,
                    IsLive = content.ContentType == ContentType.Live,
                });

                _logger.Debug("Re-queued download for '{0}' (content {1})", content.Title, content.Id);
            }
        }

        // Queued downloads survive a restart along with their command. Content still marked as queued
        // without one would stay that way forever.
        private void ReleaseAbandonedContent()
        {
            var queuedIds = _commandQueue.All()
                .Where(c => c.Status == CommandStatus.Queued)
                .Select(c => c.Body)
                .OfType<DownloadContentCommand>()
                .Select(c => c.ContentId)
                .ToHashSet();

            foreach (var content in _contentService.GetAllQueued().Where(c => !queuedIds.Contains(c.Id)))
            {
                content.Status = content.PreviousStatus ?? ContentStatus.Missing;
                content.PreviousStatus = null;
                _contentService.UpdateContent(content);

                _logger.Info("'{0}' was marked as queued but has no download; reset to {1}", content.Title, content.Status);
            }
        }
    }
}
