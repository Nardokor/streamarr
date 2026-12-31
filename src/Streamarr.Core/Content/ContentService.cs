using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using Streamarr.Core.Datastore.Events;
using Streamarr.Core.Messaging.Events;

namespace Streamarr.Core.Content
{
    public interface IContentService
    {
        Content GetContent(int contentId);
        List<Content> GetByChannelId(int channelId);
        Content FindByPlatformContentId(int channelId, string platformContentId);
        List<Content> GetMissingContent(int channelId);
        List<Content> GetAllMissing();
        List<Content> GetAllDownloaded();
        List<Content> GetAllDownloadedOrMirrored();
        List<Content> GetAllDownloading();
        List<Content> GetAllQueued();
        List<Content> GetAllLiveNow();
        List<Content> GetUpcomingBetween(DateTime startUtc, DateTime endUtc);
        List<Content> GetAllRecording();
        List<Content> GetAllWanted();

        // Returns the existing item if the channel already has this video.
        Content AddContent(Content content);

        // Skips videos the channel already has and returns the ones that were added.
        List<Content> AddContents(List<Content> contents);

        Content UpdateContent(Content content);
        void DeleteContent(int contentId);
        void DeleteByChannelId(int channelId);
    }

    public class ContentService : IContentService
    {
        private readonly IContentRepository _repo;
        private readonly IEventAggregator _eventAggregator;
        private readonly Logger _logger;

        // Syncs and imports look a video up long before they add it, and can overlap. Checking again
        // and adding under one lock keeps them from adding the same video twice.
        private readonly object _addLock = new object();

        public ContentService(IContentRepository repo,
                              IEventAggregator eventAggregator,
                              Logger logger)
        {
            _repo = repo;
            _eventAggregator = eventAggregator;
            _logger = logger;
        }

        public Content GetContent(int contentId)
        {
            return _repo.Get(contentId);
        }

        public List<Content> GetByChannelId(int channelId)
        {
            return _repo.GetByChannelId(channelId);
        }

        public Content FindByPlatformContentId(int channelId, string platformContentId)
        {
            return _repo.FindByPlatformContentId(channelId, platformContentId);
        }

        public List<Content> GetMissingContent(int channelId)
        {
            return _repo.GetWithoutFiles(channelId);
        }

        public List<Content> GetAllMissing()
        {
            return _repo.GetAllMissing();
        }

        public List<Content> GetAllDownloaded()
        {
            return _repo.GetAllDownloaded();
        }

        public List<Content> GetAllDownloadedOrMirrored()
        {
            return _repo.GetAllDownloadedOrMirrored();
        }

        public List<Content> GetAllDownloading()
        {
            return _repo.GetAllDownloading();
        }

        public List<Content> GetUpcomingBetween(DateTime startUtc, DateTime endUtc)
        {
            return _repo.GetUpcomingBetween(startUtc, endUtc);
        }

        public List<Content> GetAllLiveNow()
        {
            return _repo.GetAllLiveNow();
        }

        public List<Content> GetAllQueued()
        {
            return _repo.GetAllQueued();
        }

        public List<Content> GetAllRecording()
        {
            return _repo.GetAllRecording();
        }

        public List<Content> GetAllWanted()
        {
            return _repo.GetAllWanted();
        }

        public Content AddContent(Content content)
        {
            lock (_addLock)
            {
                var existing = _repo.FindByPlatformContentId(content.ChannelId, content.PlatformContentId);
                if (existing != null)
                {
                    _logger.Debug("'{0}' was already added to channel {1}", content.Title, content.ChannelId);
                    return existing;
                }

                _logger.Debug("Adding content '{0}' for channel {1}", content.Title, content.ChannelId);
                return _repo.Insert(content);
            }
        }

        public List<Content> AddContents(List<Content> contents)
        {
            List<Content> added;

            lock (_addLock)
            {
                added = contents
                    .DistinctBy(c => (c.ChannelId, c.PlatformContentId))
                    .Where(c => _repo.FindByPlatformContentId(c.ChannelId, c.PlatformContentId) == null)
                    .ToList();

                _repo.InsertMany(added);
            }

            // InsertMany doesn't publish model events, so the UI never hears about
            // content added during a sync. One event is enough: clients respond by
            // re-fetching the creator's content list.
            if (added.Count > 0)
            {
                _eventAggregator.PublishEvent(new ModelEvent<Content>(added[0], ModelAction.Created));
            }

            return added;
        }

        public Content UpdateContent(Content content)
        {
            return _repo.Update(content);
        }

        public void DeleteContent(int contentId)
        {
            _repo.Delete(contentId);
        }

        public void DeleteByChannelId(int channelId)
        {
            var contents = _repo.GetByChannelId(channelId);
            _repo.DeleteMany(contents);
        }
    }
}
