using System.Globalization;

namespace Autoseeder.Client.Services;

internal sealed class ScheduledStartService
{
    private const string TaskName = "5thMR Autoseeder Scheduled Start";

    public void Schedule(DateTime localStart, bool wakeToRun) => Schedule(TaskName, localStart, wakeToRun);

    internal static void Schedule(string taskName, DateTime localStart, bool wakeToRun)
    {
        if (localStart <= DateTime.Now.AddMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(localStart), "Время запуска должно быть минимум на минуту позже текущего.");

        dynamic service = CreateService();
        service.Connect();
        dynamic folder = service.GetFolder("\\");
        dynamic definition = service.NewTask(0);
        definition.RegistrationInfo.Description = "Запускает 5thMR Autoseeder в режиме автосидинга.";
        definition.Settings.Enabled = true;
        definition.Settings.StartWhenAvailable = true;
        definition.Settings.WakeToRun = wakeToRun;
        definition.Settings.ExecutionTimeLimit = "PT0S";
        definition.Settings.MultipleInstances = 2;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Principal.LogonType = 3;
        definition.Principal.RunLevel = 0;

        dynamic trigger = definition.Triggers.Create(1);
        trigger.StartBoundary = localStart.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        trigger.Enabled = true;

        dynamic action = definition.Actions.Create(0);
        action.Path = Environment.ProcessPath ?? throw new InvalidOperationException("Не удалось определить путь приложения.");
        action.Arguments = "--scheduled-start";
        action.WorkingDirectory = AppContext.BaseDirectory;

        folder.RegisterTaskDefinition(taskName, definition, 6, null, null, 3, null);
    }

    internal static DateTime? NextRun(string taskName = TaskName)
    {
        dynamic service = CreateService();
        service.Connect();
        dynamic folder = service.GetFolder("\\");
        try
        {
            dynamic task = folder.GetTask(taskName);
            DateTime next = task.NextRunTime;
            return task.Enabled && next > DateTime.Now ? next : null;
        }
        catch (Exception ex) when (IsMissing(ex)) { return null; }
    }

    public void Remove() => Remove(TaskName);

    internal static void Remove(string taskName)
    {
        dynamic service = CreateService();
        service.Connect();
        dynamic folder = service.GetFolder("\\");
        try { folder.DeleteTask(taskName, 0); }
        // The COM binder also maps ERROR_FILE_NOT_FOUND to FileNotFoundException.
        catch (Exception ex) when (IsMissing(ex)) { }
    }

    private static bool IsMissing(Exception ex) => ex.HResult == unchecked((int)0x80070002);

    private static dynamic CreateService()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new PlatformNotSupportedException("Планировщик заданий Windows недоступен.");
        return Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Не удалось подключиться к планировщику заданий Windows.");
    }
}
