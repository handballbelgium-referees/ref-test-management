namespace Handball.Belgium.RefTestManagement.Application.Settings;

public enum SettingId
{
    EnabledLanguages, PassingPercentage, InCorrect, NotAnswered, NegativeScore, PenalizeGuessingStrategy,
    ExpirationIfNotStarted, ScheduledDelayMinutes, PollingIntervalSeconds, BatchSize,
    StandaloneScore, StandaloneReview, SessionScore, SessionReview
}

public enum SettingAccess { Live, Restart, Fixed, Deploy, Status, Secret, Impact }
public enum SettingSource { Code, File, Environment, CommandLine, Deployment, Mixed, Saved, Locked }
public enum SettingKind { ReadOnly, Number, Boolean, Languages, Publication }
public enum SettingConsumer { Api, Worker, Both }

/// <summary>Only entries with a closed ID can be changed. Key is also the stable localization identifier.</summary>
public sealed record SettingDefinition(string Key, string Group, SettingAccess Access, SettingConsumer Consumer,
    SettingId? Id = null, SettingKind Kind = SettingKind.ReadOnly, int? Minimum = null, int? Maximum = null,
    string? Unit = null);
