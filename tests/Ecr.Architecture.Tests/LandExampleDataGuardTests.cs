using System.Diagnostics;
using System.Text;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The repository holds invented example dictionaries; the customer's own lists live outside git
/// (<c>tools/land/LandPrivateData.Lib.ps1</c>). A permit's code is its number, so loading the example into a database that
/// already has the registry would ADD invented permits next to the real ones. These tests run the real scripts against a
/// recording stand-in for <c>EcrApi.ps1</c> (no network): without the private lists the scripts stop, the example needs
/// <c>-ExampleData</c>, and even then it is refused as a whole when the database has any of the Land registries.
/// </summary>
/// <remarks>Mutation: empty <c>Assert-LandExampleTarget</c> - the «refused» tests go red; make
/// <c>Resolve-LandContractDir</c> return the example instead of throwing - the «without private lists» test goes red.</remarks>
public sealed class LandExampleDataGuardTests
{
    /// <summary>Same function names as EcrApi.ps1; every non-GET call is printed as «CALL …». ECR_FAKE_EXISTING=1: all exist, a code: that one.</summary>
    private const string FakeApi = """
        $script:Known = @{}
        function Read-Utf8Csv([string]$Path) { return @(Import-Csv -LiteralPath $Path -Encoding UTF8) }
        function Assert-LocalBaseUrl([string]$Url) { }
        function Set-EcrStandConfirmation([string]$Stand, [string]$Url) { }
        function Connect-Ecr([string]$BaseUrl, [string]$User, $Password) { }
        function Assert-EcrOk($Response, [string]$What) { }
        function Get-EcrErrorCode($Response) { return '' }
        function Invoke-Ecr {
            param([string]$Method, [string]$Path, $Body = $null, [hashtable]$Headers = @{})
            if ($Method -ne 'GET') { Write-Host "CALL $Method $Path $(if ($Path -like '*/entries') { $Body.code })" }
            $json = $null
            $code = if ($Path -match '/registries/([^/?]+)') { $Matches[1] } else { '' }
            if ($Method -eq 'POST' -and $Path -eq '/api/v1/registries') { $script:Known[$Body.code] = $true; $json = [pscustomobject]@{ id = 7; code = $Body.code } }
            elseif ($Path -like '*/definition') {
                $fields = if ($env:ECR_FAKE_EXISTING) { @([pscustomobject]@{ code = 'NAME' }) } else { @() }
                $json = [pscustomobject]@{ id = 7; codeMode = 'Manual'; definitionVersion = 1; fields = $fields }
            }
            elseif ($Path -like '*/entries?*') { $json = if ($env:ECR_FAKE_EXISTING) { @([pscustomobject]@{ code = 'KEPT_1' }) } else { @() } }
            elseif ($Path -eq '/api/v1/registries' -and $env:ECR_FAKE_EXISTING) {
                $json = @('LAND_AREA', 'LAND_CONTRACTOR', 'LAND_REGION', 'LAND_LOCATION', 'LAND_ONOFFSHORE', 'LAND_ACTIVITY', 'LAND_PERMIT', 'LAND_PERMITNUMBERS') |
                    Where-Object { $env:ECR_FAKE_EXISTING -in '1', $_ } | ForEach-Object { [pscustomobject]@{ id = 7; code = $_ } }
            }
            return [pscustomobject]@{ Status = 200; Json = $json; Text = '' }
        }
        """;

    private const string Contract = "docs/delivery/reference-data/land-contract";

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("1")]
    [InlineData("LAND_REGION")]
    [InlineData("LAND_PERMIT")]
    [InlineData("LAND_PERMITNUMBERS")]
    public void Example_is_refused_as_a_whole_when_any_land_registry_exists(string existing)
    {
        using var stand = new Stand();
        var output = stand.Import(existing, expectSuccess: false, ["-ExampleData"]);

        Assert.Contains("LAND-EXAMPLE-REFUSED", output, StringComparison.Ordinal);
        Assert.DoesNotContain("CALL ", output, StringComparison.Ordinal);
    }

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Without_private_lists_the_import_stops_before_any_write(bool existing, bool pointAtExample)
    {
        using var stand = new Stand();
        var output = stand.Import(existing, expectSuccess: false, pointAtExample ? ["-DataDir", stand.ExampleDir] : []);

        Assert.Contains("LAND-NO-PRIVATE-DATA", output, StringComparison.Ordinal);
        Assert.DoesNotContain("CALL ", output, StringComparison.Ordinal);
    }

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("", "LAND-NO-PRIVATE-DATA")]
    [InlineData("-Example", "left=1")]
    [InlineData("-Unused", "left=1")]
    public void Template_build_stops_without_private_entries_when_it_writes_registries(string mode, string expected)
    {
        using var stand = new Stand();
        var output = stand.Run(
            """
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PSScriptRoot 'LandPrivateData.Lib.ps1')
            $m = [pscustomobject]@{ registries = @([pscustomobject]@{ code = 'R1'; exampleData = $true; entries = @() }) }
            try { $left = @(Use-LandPrivateRegistryEntries -Model $m
            """.TrimEnd() + " " + mode + "); Write-Host \"left=$($left.Count)\" } catch { Write-Host $_.Exception.Message }\n",
            existing: false);

        Assert.Contains(expected, output, StringComparison.Ordinal);

        // Only the stages that write no registry may go on without the lists.
        var build = File.ReadAllText(Path.Combine(SourceTree.Root, "tools", "land", "Build-LandTemplate.ps1"));
        Assert.Contains("$_ -in 'All', 'Registries', 'Contract'", build, StringComparison.Ordinal);
        Assert.Contains("-Example:$ExampleData -Unused:(-not $writesRegistries)", build, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Example_fills_a_fresh_database_and_says_it_is_an_example()
    {
        using var stand = new Stand();
        var output = stand.Import(existing: false, "-ExampleData");

        Assert.Contains("EXAMPLE DATA", output, StringComparison.Ordinal);
        Assert.Equal(7, Count(output, "CALL POST /api/v1/registries "));
        Assert.Equal(179, Count(output, "/entries "));
        Assert.Equal(165, Count(output, "/entries EX_"));   // the other 14: regions, on/offshore, activities
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Private_lists_win_and_add_their_missing_rows_to_an_existing_registry()
    {
        using var stand = new Stand();
        stand.WritePrivateLists();
        var output = stand.Import(existing: true);

        Assert.DoesNotContain("EXAMPLE DATA", output, StringComparison.Ordinal);
        // One own row in the permit list, everything else empty: exactly that row is posted.
        Assert.Contains("CALL POST /api/v1/registries/LAND_PERMIT/entries OWN_1", output, StringComparison.Ordinal);
        Assert.Equal(1, Count(output, "CALL "));

        // The explicit switch for a fresh test database does not open an existing one.
        var example = stand.Import("1", expectSuccess: false, ["-ExampleData"]);
        Assert.Contains("LAND-EXAMPLE-REFUSED", example, StringComparison.Ordinal);
        Assert.DoesNotContain("CALL ", example, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Template_build_checks_the_example_once_before_any_registry_is_written()
    {
        var build = File.ReadAllText(Path.Combine(SourceTree.Root, "tools", "land", "Build-LandTemplate.ps1"));
        string[] steps =
        [
            "$exampleChecked = $checkExample -and (Test-ExampleTarget)", "if (Want 'Accounts') { Stage-Accounts }",
            "-not $exampleChecked -and -not (Test-ExampleTarget)", "if ($checkExample -and (Want 'Contract')) { Stage-Contract }",
            "if (Want 'Registries') { Stage-Registries }", "if (-not $checkExample -and (Want 'Contract')) { Stage-Contract }",
        ];
        var order = steps.Select(part => build.IndexOf(part, StringComparison.Ordinal)).ToArray();

        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
    }

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("$true", 0)]
    [InlineData("$false", 1)]
    public void Template_build_treats_example_registries_of_the_model_the_same_way(string exampleData, int expectedPosts)
    {
        using var stand = new Stand();
        var output = stand.Run(
            """
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PSScriptRoot 'EcrApi.ps1')
            . (Join-Path $PSScriptRoot 'LandPrivateData.Lib.ps1')
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($args[0], [ref]$null, [ref]$null)
            $fn = $ast.Find({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -eq 'Ensure-Registry' }, $true)
            . ([scriptblock]::Create($fn.Extent.Text))
            function Log([string]$m) { Write-Host $m }
            function Api { param([string]$Method, [string]$Path, $Payload = $null, [hashtable]$Headers = @{}) return Invoke-Ecr -Method $Method -Path $Path -Body $Payload }
            $S = @{ Registries = @{} }
            """ + "\n$n = Ensure-Registry ([pscustomobject]@{ code = 'LAND_PERMITNUMBERS'; nameEn = 'x'; fieldNames = $null; fieldSpecs = $null; exampleData = "
                + exampleData + "; entries = @([pscustomobject]@{ code = 'NEW_1'; name = 'NEW_1'; en = 'NEW_1'; ru = '' }) })\n"
                + "Write-Host \"id=$($S.Registries['LAND_PERMITNUMBERS'])\"\n",
            existing: true,
            Path.Combine(SourceTree.Root, "tools", "land", "Build-LandTemplate.ps1"));

        Assert.Equal(expectedPosts, Count(output, "CALL POST"));
        Assert.Contains("id=7", output, StringComparison.Ordinal);
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    /// <summary>A copy of the scripts and the example in a temporary tree, with the recording API next to them.</summary>
    private sealed class Stand : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ecr-land-example-" + Guid.NewGuid().ToString("N"));

        public Stand()
        {
            Directory.CreateDirectory(Tools);
            Directory.CreateDirectory(Private);
            Directory.CreateDirectory(Path.Combine(_root, Contract));
            foreach (var name in new[] { "Import-ContractDictionaries.ps1", "LandPrivateData.Lib.ps1" })
            {
                File.Copy(Path.Combine(SourceTree.Root, "tools", "land", name), Path.Combine(Tools, name));
            }

            foreach (var file in Directory.GetFiles(Path.Combine(SourceTree.Root, Contract)))
            {
                File.Copy(file, Path.Combine(_root, Contract, Path.GetFileName(file)));
            }

            Write(Path.Combine(Tools, "EcrApi.ps1"), FakeApi);
        }

        private string Tools => Path.Combine(_root, "tools", "land");

        public string ExampleDir => Path.Combine(_root, Contract);

        private string Private => Path.Combine(_root, "private");

        /// <summary>Private lists: no example mark, one permit of their own, the other dictionaries empty.</summary>
        public void WritePrivateLists()
        {
            var dir = Path.Combine(Private, "land-contract");
            Directory.CreateDirectory(dir);
            foreach (var csv in new[] { "area", "contractor", "region", "location", "onoffshore", "activity" })
            {
                Write(Path.Combine(dir, csv + ".csv"), "code,NAME,display_en,display_ru,ordinal\nKEPT_1,Kept,Kept,,1\n");
            }

            Write(Path.Combine(dir, "permit.csv"), "code,NAME,display_en,display_ru,ordinal\nKEPT_1,Kept,Kept,,1\nOWN_1,Own,Own,,2\n");
            var manifest = File.ReadAllText(Path.Combine(_root, Contract, "header-fields.json"));
            Write(Path.Combine(dir, "header-fields.json"), manifest.Replace("\"exampleData\": true,", string.Empty, StringComparison.Ordinal));
        }

        public string Import(bool existing, params string[] more) => Import(existing, expectSuccess: true, more);

        public string Import(bool existing, bool expectSuccess, string[] more) => Import(existing ? "1" : string.Empty, expectSuccess, more);

        public string Import(string existing, bool expectSuccess, string[] more) => Execute(
            Path.Combine(Tools, "Import-ContractDictionaries.ps1"), existing,
            ["-BaseUrl", "http://localhost:1", "-ConfirmStand", "localhost:1", .. more], expectSuccess);

        public string Run(string script, bool existing, params string[] arguments)
        {
            var file = Path.Combine(Tools, "harness.ps1");
            Write(file, script);
            return Execute(file, existing ? "1" : string.Empty, arguments);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        // Windows PowerShell 5.1 reads a script without a BOM in the ANSI code page.
        private static void Write(string path, string text) => File.WriteAllText(
            path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: path.EndsWith(".ps1", StringComparison.Ordinal)));

        private string Execute(string file, string existing, string[] arguments, bool expectSuccess = true)
        {
            var start = new ProcessStartInfo(DeployScriptHarness.FindPowerShell())
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8,
            };
            start.Environment["ECR_PRIVATE_DATA"] = Private;
            start.Environment["ECR_FAKE_EXISTING"] = existing;
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file }.Concat(arguments))
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("PowerShell did not start");
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True((process.ExitCode == 0) == expectSuccess, $"exit code {process.ExitCode}: {stdout}{stderr.Result}");

            return stdout + stderr.Result;
        }
    }
}
