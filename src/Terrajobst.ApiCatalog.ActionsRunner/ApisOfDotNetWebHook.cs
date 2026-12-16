namespace Terrajobst.ApiCatalog.ActionsRunner;

public abstract class ApisOfDotNetWebHook
{
    public abstract Task InvokeAsync(ApisOfDotNetWebHookSubject subject);

    public virtual Task InvokeAsync(ApisOfDotNetWebHookSubject subject, string generationId)
    {
        throw new NotSupportedException("This webhook does not support generation acknowledgments.");
    }
}