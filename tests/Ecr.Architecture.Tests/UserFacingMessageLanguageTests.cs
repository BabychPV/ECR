using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ 25.11 (людина: «не забувай про мову — чому помилки українською»): текст, який сервер віддає людині в полі
/// повідомлення DTO, — ключем каталогу мовою читача, а не українським літералом.
/// </summary>
/// <remarks>
/// ⛔ Предмет. Банер сітки «required column(s) missing» показував «Колонка «Land_TypeFuel» обов'язкова для
/// методології …» в англійському інтерфейсі (<c>PatchCellsHandler.RequiredInputMessage</c>), а діалог підтвердження
/// правки поза вікном — «Місяць 03.2026 поза вікном дії …» (<c>PeriodAccessRules</c> → <c>CellConfirmations</c>).
/// Сторож ловить обидва класи там, де текст народжується: (1) конструктор <c>ValidationMessage</c>/
/// <c>ValidationMessageDto</c> з кириличним літералом — текст лише з шаблону за ключем (<c>MessageKey</c> поруч із
/// літералом не рятує: читач бачить саме <c>Message</c>); (2) <c>new PeriodRuleOutcome(…)</c> і
/// <c>AllowWithConfirmation(…)</c> з кириличним літералом (пояснення — <c>DetailKey</c> + <c>DetailIn</c>).
/// <para>
/// ⚠ Межа: текст, складений у змінну заздалегідь і переданий у конструктор, сторож не бачить; журнали й внутрішні
/// винятки — поза предметом (людині їх не показують, а винятки з ключем має свій сторож
/// <c>MessageKeyRatchetTests</c>).
/// </para>
/// </remarks>
public sealed partial class UserFacingMessageLanguageTests
{
    [GeneratedRegex("\"(?:[^\"\\\\\\n]|\\\\.)*[\\u0400-\\u04FF](?:[^\"\\\\\\n]|\\\\.)*\"")]
    private static partial Regex CyrillicLiteral();

    [GeneratedRegex(@"new\s+(?:Validation\.)?ValidationMessage(?:Dto)?\s*\(")]
    private static partial Regex ValidationMessageCtor();

    [GeneratedRegex(@"new\s+ExpressionDiagnostic\s*\(")]
    private static partial Regex DiagnosticCtor();

    /// <summary>Number of arguments in a text that starts with the opening bracket of a call.</summary>
    private static int TopLevelArguments(string call)
    {
        var depth = 0;
        var count = 1;
        var inString = false;
        for (var i = 0; i < call.Length; i++)
        {
            var c = call[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
            }
            else if (c == '"')
            {
                inString = true;
            }
            else if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}')
            {
                depth--;
            }
            else if (c == ',' && depth == 1)
            {
                count++;
            }
        }

        return count;
    }

    [GeneratedRegex(@"new\s+PeriodRuleOutcome\s*\(|AllowWithConfirmation\s*\(")]
    private static partial Regex AccessHintSite();

    /// <remarks>
    /// Мутація: повернути в <c>RequiredInputCollector.Messages</c> колишнє
    /// <c>$"Колонка «{columnCode}» обов'язкова для методології …"</c> прямо в конструктор без <c>MessageKey:</c> —
    /// тест червоний і називає файл і рядок.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Повідомлення_валідації_для_людини_не_народжуються_українським_літералом()
    {
        var files = SourceTree.Production("Ecr.Application", "Ecr.Infrastructure", "Ecr.Api", "Ecr.Domain");

        // ⛔ Порожній перелік файлів дав би зелене без жодної перевірки.
        Assert.NotEmpty(files);

        var offenders = new List<string>();
        var sites = 0;
        foreach (var file in files)
        {
            var text = StripLineComments(file.Text);
            foreach (Match site in ValidationMessageCtor().Matches(text))
            {
                sites++;
                var args = Arguments(text, site.Index + site.Length - 1);
                if (CyrillicLiteral().IsMatch(args))
                {
                    offenders.Add($"{file.Path}:{LineOf(text, site.Index)}");
                }
            }

            foreach (Match site in AccessHintSite().Matches(text))
            {
                sites++;
                var args = Arguments(text, site.Index + site.Length - 1);
                if (CyrillicLiteral().IsMatch(args))
                {
                    offenders.Add($"{file.Path}:{LineOf(text, site.Index)}");
                }
            }
        }

        // A diagnostic of template publication and of rule expressions reaches the template author: it needs a catalogue key.
        var diagnosticSites = 0;
        foreach (var file in files.Where(f => f.Path.Contains("Ecr.Application", StringComparison.Ordinal)))
        {
            var text = StripLineComments(file.Text);
            foreach (Match site in DiagnosticCtor().Matches(text))
            {
                diagnosticSites++;
                var args = Arguments(text, site.Index + site.Length - 1);
                if (CyrillicLiteral().IsMatch(args) || TopLevelArguments(args) < 5)
                {
                    offenders.Add($"{file.Path}:{LineOf(text, site.Index)}");
                }
            }
        }

        Assert.True(diagnosticSites > 0, "No ExpressionDiagnostic constructor was found: the guard is broken.");

        // ⛔ Регулярка, що перестала збігатися, теж дала б зелене.
        Assert.True(sites > 0, "Не знайдено жодного конструктора ValidationMessage — сторож зламався.");

        Assert.True(
            offenders.Count == 0,
            "Текст для людини народжується українським літералом без ключа каталогу (✎ 25.11). Заведи ключ у "
            + "ValidationMessageTemplates + сід en/ru/kz і передай MessageKey/Params (або DetailKey):"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [GeneratedRegex(@"Require(?:Draft|Own)\(\s*(?:[^;]*?,\s*)?""[^""]*[Ѐ-ӿ]")]
    private static partial Regex PartLiteral();

    [GeneratedRegex(@"new\(""(?<code>\w+)"",\s*""[^""]*"",\s*Family\)")]
    private static partial Regex MethodologyPartDeclaration();

    /// <summary>
    /// AC-1 (✎ 25.11): предмет відмови версії методології («склад формул», «Константа») — ключ каталогу
    /// <c>methodology.part.*</c>/<c>methodology.child.*</c> із текстом у en/ru/kz, а не український літерал у
    /// <c>RequireDraft</c>/<c>RequireOwn</c>.
    /// </summary>
    /// <remarks>
    /// Мутація: повернути <c>RequireDraft("склад формул")</c> у <c>MethodologyVersion.AddFormula</c> — перший пункт червоний
    /// (і код не збереться); прибрати рядок <c>methodology.part.formulaSet</c> із сіду — другий червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Предмет_відмови_версії_методології_має_ключ_каталогу_у_трьох_мовах()
    {
        var source = SourceTree.Production("Ecr.Domain")
            .Single(f => f.Path.EndsWith("MethodologyVersion.cs", StringComparison.Ordinal));
        var text = StripLineComments(source.Text);

        Assert.DoesNotMatch(PartLiteral(), text);

        var parts = MethodologyPartDeclaration().Matches(text).Select(m => m.Groups["code"].Value).ToList();

        // ⛔ Регулярка, що перестала збігатися, дала б зелене без жодної перевірки.
        Assert.True(parts.Count >= 25, $"Знайдено лише {parts.Count} предметів відмови — сторож зламався.");

        var seed = SeedSql.Text;
        var missing = new List<string>();
        foreach (var (owner, family) in new[] { ("DraftPart", "methodology.part"), ("OwnPart", "methodology.child") })
        {
            foreach (var code in parts.Where(c => DeclaredIn(text, owner, c)))
            {
                foreach (var lang in new[] { "en", "ru", "kz" })
                {
                    if (!seed.Contains($"(N'{family}.{code}', N'{lang}'", StringComparison.Ordinal))
                    {
                        missing.Add($"{family}.{code} [{lang}]");
                    }
                }
            }
        }

        Assert.True(
            missing.Count == 0,
            "Немає рядка каталогу (сід, файл фічі І18N-server-language-rest.sql): " + string.Join(", ", missing));
    }

    /// <summary>Ключі каталогу, які названо в коді цієї пачки (✎ 25.11); кожен мусить бути в сіді en/ru/kz.</summary>
    private static readonly string[] RestKeys =
    [
        "err.ECR-UOM-4221.differentDimension",
        "periodState.skipped.backward",
        "notify.delivery.duplicateSuppressed",
        "notify.delivery.noSender",
        "notify.delivery.noRecipients",
        // ✎ 17.12 (integ-ms-formulas-api-retire): audit.reason.methodologyImported сервер більше не пише (імпорт пакета v1
        // прибрано); ключ лишається в сіді й клієнті (structureChangeReason.ts) — ним читаються наявні записи журналу.
        "audit.reason.permitActivated",
        "audit.reason.permitDraftDeleted",
        "audit.reason.permitRenewed",
        "audit.reason.projectCloned",
        "audit.reason.registryCsvImported",
        "audit.reason.flaringRegistryProvisioned",
        "audit.reason.flertMirrorProvisioned",
        "audit.reason.flertGasOwnedByEcr",
        "audit.reason.registryRelinked",
    ];

    [GeneratedRegex(@"ChangeReason\s*:\s*\$?""[^""\n]*[\u0400-\u04FF]")]
    private static partial Regex ChangeReasonLiteral();

    /// <summary>
    /// AC-2 (✎ 25.11): причина зміни в журналі структури (<c>ChangeReason:</c>) пишеться конвертом
    /// <c>StoredMessage.Encode(ключ, …)</c>; клієнт (<c>structureChangeReasonText</c>) і експорт розгортають його мовою читача.
    /// Старі рядки в журналі — дані, лишаються читабельними як є.
    /// </summary>
    /// <remarks>
    /// Межа: бачить літерал, що починається в тому самому рядку, що й <c>ChangeReason:</c>.
    /// Мутація: повернути в <c>CloneProjectHandler</c> <c>ChangeReason: $"Клон проєкту …"</c> — червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Причина_зміни_в_журналі_не_пишеться_українським_літералом()
    {
        var files = SourceTree.Production("Ecr.Application", "Ecr.Infrastructure", "Ecr.Api", "Ecr.Domain");
        var offenders = new List<string>();
        var sites = 0;
        foreach (var file in files)
        {
            var text = StripLineComments(file.Text);
            sites += Regex.Count(text, @"ChangeReason\s*:");
            foreach (Match site in ChangeReasonLiteral().Matches(text))
            {
                offenders.Add($"{file.Path}:{LineOf(text, site.Index)}");
            }
        }

        Assert.True(sites > 0, "Не знайдено жодного ChangeReason: — сторож зламався.");
        Assert.True(
            offenders.Count == 0,
            "ChangeReason — український літерал: StoredMessage.Encode(\"audit.reason.…\") + ключ у сід і case у structureChangeReason.ts (✎ 25.11):"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Ключі_причин_журналу_розгортає_клієнт()
    {
        var client = File.ReadAllText(Path.Combine(
            SourceTree.Root, "src", "Ecr.Web", "src", "features", "audit", "structureChangeReason.ts"));
        var missing = RestKeys
            .Where(k => k.StartsWith("audit.reason.", StringComparison.Ordinal))
            .Where(k => !client.Contains($"case '{k}':", StringComparison.Ordinal))
            .ToList();

        Assert.True(
            missing.Count == 0,
            "Клієнт не розгортає ключ причини (додай case у structureChangeReason.ts): " + string.Join(", ", missing));
    }

    [GeneratedRegex(@"(?:\bAppendAsync|\bMarkFailed)\s*\(")]
    private static partial Regex DeliveryFailureSite();

    /// <summary>
    /// AC-3 (✎ 25.11): причина відмови доставки сповіщення (журнал доставок, outbox) пишеться конвертом
    /// <c>StoredMessage.Encode(ключ, …)</c>, а не українським літералом: читач бачить її мовою інтерфейсу.
    /// </summary>
    /// <remarks>
    /// Мутація: повернути в <c>NotificationDispatcher</c> «Відправника для транспорту … не зареєстровано» літералом — червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Причина_відмови_доставки_сповіщення_не_пишеться_українським_літералом()
    {
        var files = SourceTree.Production("Ecr.Infrastructure")
            .Where(f => f.Path.Contains("Notifications", StringComparison.Ordinal)
                        || f.Path.EndsWith("OutboxDispatcher.cs", StringComparison.Ordinal))
            .ToList();
        var offenders = new List<string>();
        var sites = 0;
        foreach (var file in files)
        {
            var text = StripLineComments(file.Text);
            foreach (Match site in DeliveryFailureSite().Matches(text))
            {
                sites++;
                if (CyrillicLiteral().IsMatch(Arguments(text, site.Index + site.Length - 1)))
                {
                    offenders.Add($"{file.Path}:{LineOf(text, site.Index)}");
                }
            }
        }

        Assert.True(sites > 0, "Не знайдено жодного місця запису відмови доставки — сторож зламався.");
        Assert.True(
            offenders.Count == 0,
            "Причина відмови доставки — літерал: передай StoredMessage.Encode(ключ) і заведи ключ у сід (✎ 25.11):"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [GeneratedRegex(@"""[^""\n]*[Ѐ-ӿ][^""\n]*""\s*,\s*null\s*\)")]
    private static partial Regex CyrillicTextWithoutDetails();

    /// <summary>
    /// AC-4 (✎ 25.11): арми <c>ExceptionHandlingMiddleware.Map</c>, що самі народжують текст відмови, несуть
    /// <c>messageKey</c> (деталі не <c>null</c>); ключі цієї пачки є в сіді трьома мовами й названі в коді.
    /// </summary>
    /// <remarks>
    /// Мутація: повернути в арм <c>CK_Conv_SameDimension</c> колишнє <c>…розмірностями.", null)</c> — перший пункт червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Арми_middleware_з_власним_текстом_несуть_ключ_каталогу_а_ключі_є_у_трьох_мовах()
    {
        var all = SourceTree.Production("Ecr.Api", "Ecr.Application", "Ecr.Infrastructure", "Ecr.Domain");
        var middleware = all.Single(f => f.Path.EndsWith("ExceptionHandlingMiddleware.cs", StringComparison.Ordinal));
        var code = StripLineComments(middleware.Text);

        Assert.DoesNotMatch(CyrillicTextWithoutDetails(), code);

        var seed = SeedSql.Text;
        var joined = string.Join('\n', all.Select(f => f.Text));
        var problems = new List<string>();
        foreach (var key in RestKeys)
        {
            if (!joined.Contains($"\"{key}\"", StringComparison.Ordinal))
            {
                problems.Add($"{key}: у коді не названо");
            }

            foreach (var lang in new[] { "en", "ru", "kz" })
            {
                if (!seed.Contains($"(N'{key}', N'{lang}'", StringComparison.Ordinal))
                {
                    problems.Add($"{key} [{lang}]: немає рядка в сіді");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>Чи оголошено <paramref name="code"/> у вкладеному класі <paramref name="owner"/>.</summary>
    private static bool DeclaredIn(string text, string owner, string code)
    {
        var start = text.IndexOf($"class {owner}", StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        var end = text.IndexOf("    }", start, StringComparison.Ordinal);
        return end > start && text[start..end].Contains($"new(\"{code}\"", StringComparison.Ordinal);
    }

    /// <summary>Текст аргументів від відкривної дужки до парної закривної (рядкові літерали пропускаються).</summary>
    private static string Arguments(string text, int open)
    {
        var depth = 0;
        var inString = false;
        for (var i = open; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '(':
                    depth++;
                    break;
                case ')' when --depth == 0:
                    return text[open..(i + 1)];
            }
        }

        return text[open..];
    }

    /// <summary>Прибирає <c>//</c>-коментарі (рядок <c>///</c> теж), не чіпаючи <c>//</c> усередині літерала.</summary>
    private static string StripLineComments(string text)
        => string.Join('\n', text.Split('\n').Select(line =>
        {
            var inString = false;
            for (var i = 0; i < line.Length - 1; i++)
            {
                if (line[i] == '"' && (i == 0 || line[i - 1] != '\\'))
                {
                    inString = !inString;
                }
                else if (!inString && line[i] == '/' && line[i + 1] == '/')
                {
                    return line[..i];
                }
            }

            return line;
        }));

    private static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;
}
