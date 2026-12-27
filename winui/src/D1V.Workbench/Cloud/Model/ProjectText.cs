using System.Globalization;
using D1V.Core.Cloud;
using D1V.Core.Localization;

namespace D1V.Workbench.Cloud;

public enum ProjectStatusTone { Neutral, Success, Info, Warning, Danger }

/// <summary>How projects and deployments read (ProjectDisplayStatus in ProjectRow.swift).</summary>
public static class ProjectText
{
    public static (string Text, ProjectStatusTone Tone) Status(CloudProject project) => project.Status.ToLowerInvariant() switch
    {
        "archived" => (CloudStrings.T("Status_Archived"), ProjectStatusTone.Neutral),
        "creating" or "initializing" or "pending" or "provisioning" => (CloudStrings.T("Status_SettingUp"), ProjectStatusTone.Warning),
        "failed" or "error" => (CloudStrings.T("Status_Failed"), ProjectStatusTone.Danger),
        "" or "active" => project.IsLive ? (CloudStrings.T("Status_Live"), ProjectStatusTone.Success)
            : project.PreviewUrl is not null ? (CloudStrings.T("Status_Preview"), ProjectStatusTone.Info)
            : (CloudStrings.T("Status_Draft"), ProjectStatusTone.Neutral),
        _ => (L.CapitalizeFirst(project.Status), ProjectStatusTone.Neutral),
    };

    public static (string Text, ProjectStatusTone Tone) Status(CloudDeployment deployment) => deployment.State switch
    {
        DeploymentState.Pending => (CloudStrings.T("Deploy_Pending"), ProjectStatusTone.Warning),
        DeploymentState.Building => (CloudStrings.T("Deploy_Building"), ProjectStatusTone.Warning),
        DeploymentState.Deploying => (CloudStrings.T("Deploy_Deploying"), ProjectStatusTone.Warning),
        DeploymentState.Success => (CloudStrings.T("Deploy_Ready"), ProjectStatusTone.Success),
        DeploymentState.Failed => (CloudStrings.T("Status_Failed"), ProjectStatusTone.Danger),
        DeploymentState.Cancelled => (CloudStrings.T("Deploy_Cancelled"), ProjectStatusTone.Neutral),
        _ => (L.CapitalizeFirst(deployment.RawStatus), ProjectStatusTone.Neutral),
    };

    /// <summary>"5 minutes ago"; a date once it is more than a month old.</summary>
    public static string Relative(DateTimeOffset date, DateTimeOffset now)
    {
        var age = now - date;
        if (age < TimeSpan.FromMinutes(1)) return CloudStrings.T("Time_Now");
        if (age < TimeSpan.FromHours(1)) return Count("Time_Minute", (int)age.TotalMinutes);
        if (age < TimeSpan.FromDays(1)) return Count("Time_Hour", (int)age.TotalHours);
        if (age < TimeSpan.FromDays(30)) return Count("Time_Day", (int)age.TotalDays);
        return Date(date);
    }

    public static string Date(DateTimeOffset date) =>
        date.ToLocalTime().ToString("d", CultureInfo.GetCultureInfo(L.IsChinese ? "zh-CN" : "en-US"));

    public static string Count(string key, int count) => CloudStrings.TF(count == 1 ? key + "_One" : key + "_Many", count);
}
