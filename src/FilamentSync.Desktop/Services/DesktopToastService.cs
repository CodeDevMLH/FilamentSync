namespace FilamentSync.Desktop.Services;

public enum ToastKind { Info, Success, Error }

public record ToastMessage(Guid Id, string Text, ToastKind Kind);

public sealed class DesktopToastService
{
    private readonly List<ToastMessage> items = [];

    public IReadOnlyList<ToastMessage> Items => items;

    public event Action? Changed;

    public void Show(string text, ToastKind kind = ToastKind.Info, bool longDuration = false)
    {
        var msg = new ToastMessage(Guid.NewGuid(), text, kind);
        lock (items) items.Add(msg);
        Changed?.Invoke();

        _ = Task.Delay(longDuration ? 4500 : 2800).ContinueWith(_ =>
        {
            lock (items) items.RemoveAll(x => x.Id == msg.Id);
            Changed?.Invoke();
        });
    }
}
