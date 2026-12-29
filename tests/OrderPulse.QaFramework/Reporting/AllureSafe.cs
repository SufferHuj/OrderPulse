using System.Text;
using Allure.Net.Commons;

namespace OrderPulse.QaFramework.Reporting;

public static class AllureSafe
{
    public static async Task<T> StepAsync<T>(string stepName, Func<Task<T>> action)
    {
        if (!HasActiveTestContext())
        {
            return await action();
        }

        return await AllureApi.Step(stepName, action);
    }

    public static async Task StepAsync(string stepName, Func<Task> action)
    {
        if (!HasActiveTestContext())
        {
            await action();
            return;
        }

        await AllureApi.Step(stepName, action);
    }

    public static void AddTextAttachment(string name, string mimeType, string content, string fileExtension = ".txt")
    {
        if (!HasActiveTestContext())
        {
            return;
        }

        try
        {
            AllureApi.AddAttachment(name, mimeType, Encoding.UTF8.GetBytes(content), fileExtension);
        }
        catch
        {
            // Ignore attachment errors when running outside an active Allure step/test container.
        }
    }

    public static void AddBinaryAttachment(string name, string mimeType, byte[] bytes, string fileExtension)
    {
        if (!HasActiveTestContext())
        {
            return;
        }

        try
        {
            AllureApi.AddAttachment(name, mimeType, bytes, fileExtension);
        }
        catch
        {
            // Ignore attachment errors when running outside an active Allure step/test container.
        }
    }

    private static bool HasActiveTestContext()
    {
        try
        {
            return AllureLifecycle.Instance.Context.HasTest;
        }
        catch
        {
            return false;
        }
    }
}
