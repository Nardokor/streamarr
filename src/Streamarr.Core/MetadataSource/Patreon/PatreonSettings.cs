using FluentValidation;

namespace Streamarr.Core.MetadataSource.Patreon
{
    public class PatreonSettingsValidator : AbstractValidator<MetadataSourceSettingsBase>
    {
        public PatreonSettingsValidator()
        {
        }
    }

    public class PatreonSettings : MetadataSourceSettingsBase
    {
        private static readonly PatreonSettingsValidator _validator = new PatreonSettingsValidator();

        public PatreonSettings()
        {
            // Patreon has videos and live streams (unlisted YouTube). No shorts.
            DefaultDownloadShorts = false;
            DefaultDownloadVods = false;
            DefaultDownloadLive = true;
        }

        // Override without [FieldDefinition] so SchemaBuilder excludes these from the fields array.
        // Patreon has no shorts, and creators usually post the recording of a stream as a video.
        public override bool DefaultDownloadShorts { get; set; }
        public override bool DefaultDownloadVods { get; set; }
        public override bool DefaultKeepShorts { get; set; }
        public override bool DefaultKeepVods { get; set; }
        public override string DefaultRetentionKeepWords { get; set; } = string.Empty;

        protected override AbstractValidator<MetadataSourceSettingsBase> Validator => _validator;
    }
}
