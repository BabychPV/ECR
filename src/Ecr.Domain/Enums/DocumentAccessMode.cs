namespace Ecr.Domain.Enums;

/// <summary>
/// ✎ P-1129-ACCESS: режим доступу до документів проєкту (<c>doc.Project.DocumentAccessMode</c>).
/// </summary>
/// <remarks>
/// ⛔ Типово <see cref="Legacy"/>: міграція не змінює поведінку жодного наявного проєкту; перемикання — дія адміністратора
/// (порція 4, словом людини), відкат — назад у <see cref="Legacy"/>.
/// </remarks>
public enum DocumentAccessMode : byte
{
    /// <summary>Як доти: роль на проєкт відкриває всі документи проєкту.</summary>
    Legacy = 0,

    /// <summary>
    /// Режим власника: рольові гранти діють лише у власних документах (або з <c>Document.ViewAll</c>); чужі — лише через
    /// передачі (надання учасника); погоджує власник або суперкористувач.
    /// </summary>
    OwnerScoped = 1,
}
