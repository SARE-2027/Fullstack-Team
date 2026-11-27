namespace SARE.Domain.Enums;

public enum ShelfStatus
{
    Active,
    Disabled,
    // الموظف يملأ الرف؛ زيادة الوزن تُسجل تزويدًا لا إرجاعًا.
    Restocking
}
