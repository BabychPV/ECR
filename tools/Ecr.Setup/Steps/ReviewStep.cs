namespace Ecr.Setup.Steps;

/// <summary>
/// Крок 5 — підсумок усіх відповідей, без ЖОДНОГО значення пароля (навіть
/// замаскованого — довжина теж підказка). Лише статус "вказано"/"не
/// вказано". Це точка неповернення: <see cref="MainForm"/> підписує кнопку
/// "Далі" тут як "Встановити".
/// </summary>
internal sealed class ReviewStep(ICertificateSource certificates, Func<DateTime> now) : IWizardStep
{
    private ListView? _list;
    private WizardState? _state;

    public string Title => "Review";

    public Control BuildView()
    {
        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
        };
        _list.Columns.Add("Parameter", 220);
        _list.Columns.Add("Value", 320);

        return _list;
    }

    public void OnShow(WizardState state)
    {
        // Огляд мусить показувати ЖИВИЙ стан, не знімок з першого показу —
        // користувач міг повернутись "Назад" і щось змінити.
        _state = state;
        _list!.Items.Clear();

        AddRow("Mode", state.Mode == WizardMode.FirstDeployment ? "First deployment" : "Update existing installation");
        AddRow("SQL Server instance", state.SqlInstance);
        AddRow("Database", state.Database);
        AddRow(
            "SQL Authentication",
            state.SqlAuthIsWindows
                ? "Windows Authentication"
                : $"SQL login ({state.SqlLogin}), password: {Presence(state.SqlLoginPassword is not null)}");
        // ⛔ L10-04, D-333: довіра до сертифіката SQL без перевірки — видно перед «Встановити».
        var certificateRow = AddRow(
            "SQL Server certificate",
            state.TrustSqlServerCertificate
                ? "WARNING: trusted WITHOUT verification (TrustServerCertificate=True) - unsafe, test stand only"
                : "verified (TrustServerCertificate=False)");
        if (state.TrustSqlServerCertificate)
        {
            certificateRow.ForeColor = Color.DarkRed;
        }

        AddRow("Service account", DescribeServiceAccount(state));
        AddRow("Port", state.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddRow("Data Protection certificate", state.DataProtectionThumbprint ?? "not selected");
        AddRow("Transport", DescribeTransport(state));
        AddRow(
            "Allowed host names",
            state.AllowedHosts is null or AllowedHostsRules.Any
                ? "* (any host)"
                : state.AllowedHosts);
        AddRow("Ecr.msi file", state.MsiPath ?? "not specified");
        AddRow(
            "Database schema",
            state.Mode == WizardMode.Update
                ? (state.SkipSchema ? "do not apply (already applied separately)" : "apply")
                : (state.SkipSchema ? "do not apply (already applied by the previous attempt)" : "apply (first deployment)"));

        // ⛔ AN-117 (S2-04): пропущена перевірка копії бази (-SkipBackupCheck) — червоний рядок перед «Install».
        var backupRow = AddRow("Database backup", SchemaBackupRules.Describe(state, out var backupWarning));
        if (backupWarning)
        {
            backupRow.ForeColor = Color.DarkRed;
        }

        // ⛔ X4-05: обхід перевірки інших вузлів (-SkipOtherNodesCheck) — червоний рядок перед «Install».
        if (state.SkipOtherNodesCheck)
        {
            AddRow("Other nodes check", "SKIPPED (-SkipOtherNodesCheck) - EcrWorker and EcrApi must be stopped on EVERY other node")
                .ForeColor = Color.DarkRed;
        }

        if (state.Mode == WizardMode.FirstDeployment)
        {
            AddRow("Bootstrap administrator password", Presence(state.BootstrapPassword is not null));
            AddRow("SQL Agent job owner", state.AgentJobOwner ?? "not set");
        }
    }

    public bool Validate(out string error)
    {
        // ⛔ S11: «Встановити» — остання точка перед кроком 1 розгортання.
        // Сертифікат міг зникнути зі сховища чи прострочитися, поки майстер
        // стояв відкритим, — відмова тут зрозуміліша за зупинку deploy-ecr.ps1.
        if (_state is null)
        {
            // OnShow завжди передує Validate (MainForm.GoToIndex); закрита відмова — на випадок, якщо ні.
            error = "Go back and select the Data Protection certificate.";
            return false;
        }

        // D14-08: те саме для сертифіката HTTPS (лише в режимі HTTPS).
        return _state.TryValidateDataProtection(certificates, now(), out error)
            && _state.TryValidateTransport(certificates, now(), out error);
    }

    private static string DescribeTransport(WizardState state)
    {
        return state.Transport switch
        {
            WizardTransport.Https => $"HTTPS, certificate {state.HttpsThumbprint ?? "not selected"}",
            WizardTransport.Proxy => "HTTP behind an HTTPS reverse proxy",
            _ => "HTTP only - TEST STAND (session cookie is NOT Secure)",
        };
    }

    public void Apply(WizardState state)
    {
        // Огляд нічого не збирає — лише показує вже зібране.
    }

    private static string DescribeServiceAccount(WizardState state)
    {
        return state.ServiceAccountMode switch
        {
            ServiceAccountMode.LocalSystem => "Local System (not recommended; service registered as Manual, not started)",
            ServiceAccountMode.Gmsa => $"gMSA ({state.ServiceAccountName})",
            ServiceAccountMode.DomainUser =>
                $"{state.ServiceAccountName}, password: {Presence(state.ServicePassword is not null)}",
            _ => "not specified",
        };
    }

    private static string Presence(bool provided) => provided ? "provided" : "not provided";

    private ListViewItem AddRow(string parameter, string value)
    {
        return _list!.Items.Add(new ListViewItem(new[] { parameter, value }));
    }
}
