using System.Text;
using System.Xml;

namespace SLAutoTune.Core.Util;

/// <summary>
/// The Task Scheduler definition of Game priority's background task: SYSTEM runs the tool's copy in Program Files with
/// "priority-agent" at startup and at every sign-in (one instance at a time), with no time limit, restarted when it
/// fails, on battery too, and at normal priority (a scheduled task's default, below normal, could make it late).
/// </summary>
public static class GamePriorityTask
{
    public const string Name = "SCPSLAutoTune-GamePriority";
    /// <summary>The task's name in versions before 1.6 (SL Auto-Tune).</summary>
    public const string LegacyName = "SLAutoTune-GamePriority";
    public const string Argument = "priority-agent";

    public static string Xml(string exePath, string workingDirectory)
    {
        var settings = new XmlWriterSettings { Indent = true, Encoding = Encoding.Unicode, OmitXmlDeclaration = false };
        var sb = new StringBuilder();
        using (var w = XmlWriter.Create(new Utf16StringWriter(sb), settings))
        {
            const string ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            w.WriteStartDocument();
            w.WriteStartElement("Task", ns);
            w.WriteAttributeString("version", "1.2");

            w.WriteStartElement("RegistrationInfo", ns);
            w.WriteElementString("Author", ns, "SCPSL Auto-Tune");
            w.WriteElementString("Description", ns,
                "SCPSL Auto-Tune's Game priority: sets SCP: Secret Laboratory's priority (and CPUs, if chosen) each time the game starts. " +
                "Turn it off in SCPSL Auto-Tune (Game priority, or Restore original files).");
            w.WriteEndElement();

            w.WriteStartElement("Triggers", ns);
            w.WriteStartElement("BootTrigger", ns);
            w.WriteElementString("Enabled", ns, "true");
            w.WriteEndElement();
            w.WriteStartElement("LogonTrigger", ns);
            w.WriteElementString("Enabled", ns, "true");
            w.WriteEndElement();
            w.WriteEndElement();

            w.WriteStartElement("Principals", ns);
            w.WriteStartElement("Principal", ns);
            w.WriteAttributeString("id", "Author");
            w.WriteElementString("UserId", ns, "S-1-5-18");
            w.WriteElementString("RunLevel", ns, "HighestAvailable");
            w.WriteEndElement();
            w.WriteEndElement();

            w.WriteStartElement("Settings", ns);
            w.WriteElementString("MultipleInstancesPolicy", ns, "IgnoreNew");
            w.WriteElementString("DisallowStartIfOnBatteries", ns, "false");
            w.WriteElementString("StopIfGoingOnBatteries", ns, "false");
            w.WriteElementString("AllowHardTerminate", ns, "true");
            w.WriteElementString("StartWhenAvailable", ns, "true");
            w.WriteElementString("RunOnlyIfNetworkAvailable", ns, "false");
            w.WriteStartElement("IdleSettings", ns);
            w.WriteElementString("StopOnIdleEnd", ns, "false");
            w.WriteElementString("RestartOnIdle", ns, "false");
            w.WriteEndElement();
            w.WriteElementString("AllowStartOnDemand", ns, "true");
            w.WriteElementString("Enabled", ns, "true");
            w.WriteElementString("Hidden", ns, "false");
            w.WriteElementString("RunOnlyIfIdle", ns, "false");
            w.WriteElementString("WakeToRun", ns, "false");
            w.WriteElementString("ExecutionTimeLimit", ns, "PT0S");
            w.WriteElementString("Priority", ns, "5");
            w.WriteStartElement("RestartOnFailure", ns);
            w.WriteElementString("Interval", ns, "PT1M");
            w.WriteElementString("Count", ns, "3");
            w.WriteEndElement();
            w.WriteEndElement();

            w.WriteStartElement("Actions", ns);
            w.WriteAttributeString("Context", "Author");
            w.WriteStartElement("Exec", ns);
            w.WriteElementString("Command", ns, "\"" + exePath + "\"");
            w.WriteElementString("Arguments", ns, Argument);
            w.WriteElementString("WorkingDirectory", ns, workingDirectory);
            w.WriteEndElement();
            w.WriteEndElement();

            w.WriteEndElement();
            w.WriteEndDocument();
        }
        return sb.ToString();
    }

    /// <summary>A StringWriter that declares UTF-16, the encoding the file is written in (schtasks reads it so).</summary>
    private sealed class Utf16StringWriter : StringWriter
    {
        public Utf16StringWriter(StringBuilder sb) : base(sb, System.Globalization.CultureInfo.InvariantCulture) { }
        public override Encoding Encoding => Encoding.Unicode;
    }
}
