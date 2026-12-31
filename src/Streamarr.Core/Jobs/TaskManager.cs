using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using Streamarr.Common.Cache;
using Streamarr.Core.Backup;
using Streamarr.Core.Configuration;
using Streamarr.Core.Configuration.Events;
using Streamarr.Core.Content.Commands;
using Streamarr.Core.Creators.Commands;
using Streamarr.Core.Download.YtDlp.Commands;
using Streamarr.Core.HealthCheck;
using Streamarr.Core.Housekeeping;
using Streamarr.Core.Lifecycle;
using Streamarr.Core.Messaging.Commands;
using Streamarr.Core.Messaging.Events;
using Streamarr.Core.MetadataSource;
using Streamarr.Core.MetadataSource.YouTube;
using Streamarr.Core.ThingiProvider.Events;

namespace Streamarr.Core.Jobs
{
    public interface ITaskManager
    {
        IList<ScheduledTask> GetPending();
        List<ScheduledTask> GetAll();
        DateTime GetNextExecution(Type type);
    }

    public class TaskManager : ITaskManager,
                               IHandle<ApplicationStartedEvent>,
                               IHandle<CommandExecutedEvent>,
                               IHandleAsync<ConfigSavedEvent>,
                               IHandle<ProviderUpdatedEvent<IMetadataSource>>
    {
        private readonly IScheduledTaskRepository _scheduledTaskRepository;
        private readonly IConfigService _configService;
        private readonly MetadataSourceFactory _metadataSourceFactory;
        private readonly Logger _logger;
        private readonly ICached<ScheduledTask> _cache;

        public TaskManager(IScheduledTaskRepository scheduledTaskRepository,
                           IConfigService configService,
                           MetadataSourceFactory metadataSourceFactory,
                           ICacheManager cacheManager,
                           Logger logger)
        {
            _scheduledTaskRepository = scheduledTaskRepository;
            _configService = configService;
            _metadataSourceFactory = metadataSourceFactory;
            _cache = cacheManager.GetCache<ScheduledTask>(GetType());
            _logger = logger;
        }

        public IList<ScheduledTask> GetPending()
        {
            return _cache.Values
                         .Where(c => c.Interval > 0 && c.LastExecution.AddMinutes(c.Interval) < DateTime.UtcNow)
                         .ToList();
        }

        public List<ScheduledTask> GetAll()
        {
            return _cache.Values.ToList();
        }

        public DateTime GetNextExecution(Type type)
        {
            var scheduledTask = _cache.Find(type.FullName);

            return scheduledTask.LastExecution.AddMinutes(scheduledTask.Interval);
        }

        public void Handle(ApplicationStartedEvent message)
        {
            var defaultTasks = new List<ScheduledTask>
                {
                    new ScheduledTask
                    {
                        Interval = GetFullRefreshInterval(),
                        TypeName = typeof(RefreshCreatorCommand).FullName
                    },

                    // Only looks at channels with a stream that is live or due to start, at one API
                    // call each. See CheckLiveStreamsCommandExecutor.
                    new ScheduledTask
                    {
                        Interval = 10,
                        TypeName = typeof(CheckLiveStreamsCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = 60,
                        TypeName = typeof(ScanFourthwallCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = 60,
                        TypeName = typeof(ScanPatreonCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = 5,
                        TypeName = typeof(MessagingCleanupCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = 6 * 60,
                        TypeName = typeof(CheckHealthCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = 24 * 60,
                        TypeName = typeof(HousekeepingCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = 24 * 60,
                        TypeName = typeof(RetentionCleanupCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = 6 * 60,
                        TypeName = typeof(CheckMirroredContentCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = 24 * 60,
                        TypeName = typeof(RecycleBinCleanupCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = 24 * 60,
                        TypeName = typeof(UpdateYtDlpCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = 24 * 60,
                        TypeName = typeof(RenewWebSubSubscriptionsCommand).FullName
                    },

                    new ScheduledTask
                    {
                        Interval = GetBackupInterval(),
                        TypeName = typeof(BackupCommand).FullName
                    }
                };

            var currentTasks = _scheduledTaskRepository.All().ToList();

            _logger.Trace("Initializing jobs. Available: {0} Existing: {1}", defaultTasks.Count, currentTasks.Count);

            foreach (var job in currentTasks)
            {
                if (!defaultTasks.Any(c => c.TypeName == job.TypeName))
                {
                    _logger.Trace("Removing job from database '{0}'", job.TypeName);
                    _scheduledTaskRepository.Delete(job.Id);
                }
            }

            foreach (var defaultTask in defaultTasks)
            {
                var currentDefinition = currentTasks.SingleOrDefault(c => c.TypeName == defaultTask.TypeName) ?? defaultTask;

                currentDefinition.Interval = defaultTask.Interval;

                if (currentDefinition.Id == 0)
                {
                    currentDefinition.LastExecution = DateTime.UtcNow;
                }

                currentDefinition.Priority = defaultTask.Priority;

                _cache.Set(currentDefinition.TypeName, currentDefinition);
                _scheduledTaskRepository.Upsert(currentDefinition);
            }
        }

        private int GetBackupInterval()
        {
            var intervalMinutes = _configService.BackupInterval;

            if (intervalMinutes < 1)
            {
                intervalMinutes = 1;
            }

            if (intervalMinutes > 7)
            {
                intervalMinutes = 7;
            }

            return intervalMinutes * 60 * 24;
        }

        private int GetFullRefreshInterval()
        {
            var settings = GetMetadataSettings();
            return Math.Max(60, (settings?.RefreshIntervalHours ?? 24) * 60);
        }

        private MetadataSourceSettingsBase GetMetadataSettings()
        {
            // Use the first enabled source's settings for scheduling intervals.
            // In practice this will be YouTube until other sources are added.
            var def = _metadataSourceFactory.All().FirstOrDefault(d => d.Enable);
            return def?.Settings as MetadataSourceSettingsBase;
        }

        public void Handle(CommandExecutedEvent message)
        {
            var scheduledTask = _scheduledTaskRepository.All().SingleOrDefault(c => c.TypeName == message.Command.Body.GetType().FullName);

            if (scheduledTask != null && message.Command.Body.UpdateScheduledTask)
            {
                _logger.Trace("Updating last run time for: {0}", scheduledTask.TypeName);

                var lastExecution = DateTime.UtcNow;
                var startTime = message.Command.StartedAt.Value;

                _scheduledTaskRepository.SetLastExecutionTime(scheduledTask.Id, lastExecution, startTime);

                var cached = _cache.Find(scheduledTask.TypeName);

                cached.LastExecution = lastExecution;
                cached.LastStartTime = startTime;
            }
        }

        public void HandleAsync(ConfigSavedEvent message)
        {
            var backup = _scheduledTaskRepository.GetDefinition(typeof(BackupCommand));
            backup.Interval = GetBackupInterval();

            _scheduledTaskRepository.UpdateMany(new List<ScheduledTask> { backup });

            _cache.Find(backup.TypeName).Interval = backup.Interval;
        }

        public void Handle(ProviderUpdatedEvent<IMetadataSource> message)
        {
            UpdateScheduledIntervals();
        }

        private void UpdateScheduledIntervals()
        {
            var refresh = _scheduledTaskRepository.GetDefinition(typeof(RefreshCreatorCommand));
            if (refresh == null)
            {
                return;
            }

            refresh.Interval = GetFullRefreshInterval();

            _scheduledTaskRepository.UpdateMany(new List<ScheduledTask> { refresh });

            _cache.Find(refresh.TypeName).Interval = refresh.Interval;
        }
    }
}
