namespace SARE.Api.Services;

// مفتاح تسجيل الرفوف الجديدة في الـRAM فقط، مشترك بين كل اتصالات ShelfHub.
// مقفول افتراضيًا، والأدمن يفتحه وقت تجهيز الرفوف. أي restart للسيرفر يرجّعه مقفول.
public sealed class ShelfRegistrationGate
{
    private volatile bool _isOpen;

    public bool IsOpen => _isOpen;

    public void Set(bool open) => _isOpen = open;
}
