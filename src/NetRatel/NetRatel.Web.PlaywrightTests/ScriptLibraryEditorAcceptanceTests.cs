using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class ScriptLibraryEditorAcceptanceTests(ClientsManagementBrowserFixture browserFixture)
    : IClassFixture<ClientsManagementBrowserFixture>
{
    [Fact]
    public async Task Creation_and_copy_select_one_saved_script_with_a_usable_Monaco_editor()
    {
        var scripts = new ScriptLibraryWorkspaceFixture();
        await using var host = await ClientsManagementFixtureHost.StartAsync(scripts.Register);
        await using var context = await browserFixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1366, Height = 900 }, ColorScheme = ColorScheme.Dark });
        await context.AddInitScriptAsync("localStorage.setItem('netratel.theme.preference', 'dark');");
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        var evidence = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? Path.GetFullPath("TestResults/playwright");
        Directory.CreateDirectory(evidence);

        await page.GotoAsync(host.BaseAddress + "/scriptlibrary");
        var tree = page.GetByTestId("script-library-tree");
        await tree.GetByRole(AriaRole.Button, new() { Name = "Folder: maintenance", Exact = true }).ClickAsync();
        await SelectAsync("Disk report");
        var editor = page.GetByTestId("script-library-editor");
        var textbox = editor.GetByRole(AriaRole.Textbox, new() { Name = "Editor content", Exact = true });
        await Assertions.Expect(editor.Locator(".monaco-editor")).ToBeVisibleAsync();
        await page.GetByTestId("script-library-new").ClickAsync();
        await Assertions.Expect(page.GetByTestId("new-script-placement")).ToContainTextAsync("Visual fixture");
        await page.GetByTestId("new-script-name").FillAsync("Tenant health check.ps1");
        await CaptureAsync(page, evidence, "script-library-create-tenant-dialog");
        await SubmitAndVerifySelectionAsync("Tenant health check.ps1", "tenant");
        Assert.Equal(1, scripts.CountNamed("Tenant health check.ps1", 3));
        Assert.Empty(scripts.LastCreate!.Content);
        Assert.Equal("PowerShell", scripts.LastCreate.ScriptType);
        await page.SetViewportSizeAsync(1300, 820);
        await ReplaceContentAsync(editor, "Write-Output 'tenant acceptance'");
        await page.GetByTestId("script-editor-save").ClickAsync();
        await Assertions.Expect(page.GetByTestId("script-editor-save")).ToBeDisabledAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Refresh script library" }).ClickAsync();
        await Assertions.Expect(tree.GetByRole(AriaRole.Button, new() { Name = "Select script: Tenant health check.ps1", Exact = true })).ToBeVisibleAsync();
        Assert.Equal("Write-Output 'tenant acceptance'", scripts.LastUpdate!.Content);
        await CaptureAsync(page, evidence, "script-library-tenant-selected");

        await page.GetByTestId("script-library-new").ClickAsync();
        await ChooseScopeAsync("Shared", "Shared / Generic");
        await page.GetByTestId("new-script-name").FillAsync("Shared health check.ps1");
        await SubmitAndVerifySelectionAsync("Shared health check.ps1", "shared");
        Assert.Equal(1, scripts.CountNamed("Shared health check.ps1", null));
        await page.GetByRole(AriaRole.Button, new() { Name = "Copy to Tenant", Exact = true }).ClickAsync();
        await ChooseScopeAsync("Visual", "Visual fixture");
        await page.GetByTestId("new-script-name").FillAsync("Copied health check.ps1");
        await SubmitAndVerifySelectionAsync("Copied health check.ps1", "copy");
        Assert.Equal(1, scripts.CountNamed("Copied health check.ps1", 3));
        await SelectAsync("Disk report");
        await SelectAsync("Tenant health check.ps1");
        await Assertions.Expect(page.GetByTestId("script-editor-name")).ToHaveValueAsync("Tenant health check.ps1");
        await Assertions.Expect(editor.Locator(".monaco-editor")).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));

        Task SelectAsync(string name) => tree.GetByRole(AriaRole.Button, new() { Name = $"Select script: {name}", Exact = true }).ClickAsync();

        async Task SubmitAndVerifySelectionAsync(string name, string scenario)
        {
            var form = page.GetByTestId("new-script-form");
            await Assertions.Expect(form.GetByTestId("new-script-name")).ToHaveValueAsync(name);
            await Assertions.Expect(form.GetByTestId("new-script-placement")).ToContainTextAsync(name);
            await page.GetByTestId("new-script-create").ClickAsync();
            try
            {
                await Assertions.Expect(form).ToBeHiddenAsync();
                await Assertions.Expect(page.GetByTestId("script-editor-name")).ToHaveValueAsync(name);
                await Assertions.Expect(textbox).ToBeFocusedAsync();
            }
            catch (PlaywrightException)
            {
                await CaptureAsync(page, evidence, $"script-library-{scenario}-selection-failure");
                throw;
            }
        }

        async Task ChooseScopeAsync(string search, string scope)
        {
            await page.GetByLabel("Destination scope", new() { Exact = true }).FillAsync(search);
            await page.Locator(".mud-popover-open").GetByText(scope, new() { Exact = true }).ClickAsync();
            await Assertions.Expect(page.GetByTestId("new-script-placement")).ToContainTextAsync(scope);
        }
    }

    [Theory]
    [InlineData(1366, 768, "light")]
    [InlineData(390, 844, "dark")]
    public async Task Keyboard_selection_and_full_screen_preserve_an_editable_name_and_Monaco_draft(int width, int height, string theme)
    {
        var scripts = new ScriptLibraryWorkspaceFixture();
        await using var host = await ClientsManagementFixtureHost.StartAsync(scripts.Register);
        await using var context = await browserFixture.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            ColorScheme = theme == "dark" ? ColorScheme.Dark : ColorScheme.Light
        });
        await context.AddInitScriptAsync($"localStorage.setItem('netratel.theme.preference', '{theme}');");
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15_000);
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        var evidence = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? Path.GetFullPath("TestResults/playwright");
        Directory.CreateDirectory(evidence);
        var suffix = $"{theme}-{width}x{height}";
        try
        {
            var response = await page.GotoAsync(host.BaseAddress + "/scriptlibrary", new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
            Assert.True(response?.Ok == true, $"Script-library fixture returned {response?.Status}.");
            await page.GetByTestId("app-main-content").WaitForAsync(new() { Timeout = 90_000 });
            await page.Locator($"html[data-netratel-theme='{theme}']").WaitForAsync();
            var drawer = page.GetByTestId("app-navigation-drawer");
            if (width < 1280 && !await drawer.EvaluateAsync<bool>("e => e.classList.contains('mud-drawer--closed')"))
                await page.GetByTestId("navigation-toggle").ClickAsync();
            if (width < 1280)
                await Assertions.Expect(drawer).ToHaveClassAsync(new Regex("mud-drawer--closed"));

            var tree = page.GetByTestId("script-library-tree");
            var folder = tree.GetByRole(AriaRole.Button, new() { Name = "Folder: operations", Exact = true });
            await folder.ClickAsync();
            await Assertions.Expect(folder.Locator(".script-library-folder-count")).ToHaveTextAsync("1");
            var script = tree.GetByRole(AriaRole.Button, new() { Name = "Select script: Inventory.ps1", Exact = true });
            await Assertions.Expect(script).ToBeVisibleAsync();
            var folderBounds = (await folder.BoundingBoxAsync())!;
            var scriptBounds = (await script.BoundingBoxAsync())!;
            Assert.InRange(scriptBounds.X - folderBounds.X, 12, 30);
            Assert.True(await script.Locator(".script-library-node-name").EvaluateAsync<bool>("""
                element => {
                    const style = getComputedStyle(element);
                    return style.whiteSpace === 'nowrap' && style.textOverflow === 'ellipsis'
                        && parseFloat(style.fontSize) <= 14;
                }
                """), "Tree labels must remain compact single-line names.");
            await script.FocusAsync();
            await script.PressAsync("Enter");
            var editor = page.GetByTestId("script-library-editor");
            await editor.Locator(".monaco-editor").WaitForAsync(new() { Timeout = 90_000 });
            await ReplaceContentAsync(editor, "# inline_draft_marker");
            await Assertions.Expect(page.GetByTestId("script-editor-save")).ToBeEnabledAsync();
            await page.GetByRole(AriaRole.Textbox, new() { Name = "Script name", Exact = true }).FillAsync("Inline draft.ps1");
            await CaptureAsync(page, evidence, $"script-editor-inline-{suffix}");
            var moveTrigger = page.GetByRole(AriaRole.Button, new() { Name = "Move script", Exact = true });
            await moveTrigger.ClickAsync();
            var moveDialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Move script", Exact = true });
            await Assertions.Expect(moveDialog).ToBeVisibleAsync();
            await moveDialog.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
            await Assertions.Expect(moveDialog).ToHaveCountAsync(0);
            await Assertions.Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Script name", Exact = true })).ToHaveValueAsync("Inline draft.ps1");
            await Assertions.Expect(editor.Locator(".view-lines")).ToContainTextAsync("inline_draft_marker");

            await page.GetByRole(AriaRole.Button, new() { Name = "Edit script full screen", Exact = true }).ClickAsync();
            var dialog = page.Locator(".script-editor-dialog");
            await Assertions.Expect(dialog).ToBeVisibleAsync();
            var fullEditor = dialog.GetByTestId("script-library-editor");
            await Assertions.Expect(fullEditor.Locator(".view-lines")).ToContainTextAsync("inline_draft_marker");
            await Assertions.Expect(dialog.GetByRole(AriaRole.Textbox, new() { Name = "Script name", Exact = true })).ToHaveValueAsync("Inline draft.ps1");
            // Monaco can initialize before MudBlazor's scale entrance animation finishes.
            // Measure settled geometry, without changing the editor/viewport requirements.
            await dialog.EvaluateAsync("""
                async element => {
                    const finite = element.getAnimations().filter(animation =>
                        Number.isFinite(animation.effect?.getComputedTiming().endTime));
                    await Promise.all(finite.map(animation => animation.finished));
                }
                """);
            var geometry = await dialog.EvaluateAsync<JsonElement>("""
                element => {
                    const describe = node => {
                        if (!node) return null;
                        const rect = node.getBoundingClientRect(), style = getComputedStyle(node);
                        return { rect: rect.toJSON(), width: style.width, height: style.height,
                            maxHeight: style.maxHeight, minHeight: style.minHeight, flex: style.flex,
                            boxSizing: style.boxSizing, padding: style.padding, overflow: style.overflow,
                            transform: style.transform };
                    };
                    const frameNode = element.querySelector('[data-testid="script-library-editor-frame"]');
                    const editorNode = frameNode?.querySelector('.monaco-editor');
                    const frame = frameNode?.getBoundingClientRect(), editor = editorNode?.getBoundingClientRect();
                    const checks = {
                        frameWidth: !!frame && frame.width >= innerWidth * .85,
                        frameHeight: !!frame && frame.height >= innerHeight * .65,
                        contained: !!frame && frame.x >= -1 && frame.y >= -1 && frame.right <= innerWidth + 1 && frame.bottom <= innerHeight + 1,
                        editorHeight: !!editor && editor.height >= frame.height - 4,
                        editorWidth: !!editor && editor.width >= frame.width - 4
                    };
                    return { fits: Object.values(checks).every(Boolean), checks,
                        viewport: { width: innerWidth, height: innerHeight, dpr: devicePixelRatio },
                        dialog: describe(element), content: describe(element.querySelector('.mud-dialog-content')),
                        pane: describe(element.querySelector('[data-testid="script-editor-pane"]')),
                        toolbar: describe(element.querySelector('.script-editor-toolbar')),
                        frame: describe(frameNode), editor: describe(editorNode),
                        editorContainer: describe(element.querySelector('.monaco-editor-container')),
                        animations: element.getAnimations().map(animation => ({ name: animation.animationName,
                            state: animation.playState, time: animation.currentTime,
                            endTime: animation.effect?.getComputedTiming().endTime })) };
                }
                """);
            await File.WriteAllTextAsync(Path.Combine(evidence, $"script-editor-geometry-{suffix}.json"), geometry.GetRawText());
            Assert.True(geometry.GetProperty("fits").GetBoolean(),
                $"Full-screen Monaco must fill the available viewport without clipping or collapsing. {geometry.GetRawText()}");
            foreach (var action in new[] { "Delete selected script", "Save", "Exit full screen" })
                await Assertions.Expect(dialog.GetByRole(AriaRole.Button, new() { Name = action, Exact = true })).ToBeInViewportAsync(new() { Ratio = 1 });
            await ReplaceContentAsync(fullEditor, "# fullscreen_draft_marker");
            await dialog.GetByRole(AriaRole.Textbox, new() { Name = "Script name", Exact = true }).FillAsync("Full screen draft.ps1");
            await CaptureAsync(page, evidence, $"script-editor-fullscreen-{suffix}");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Move script", Exact = true }).ClickAsync();
            await Assertions.Expect(moveDialog).ToBeVisibleAsync();
            await moveDialog.GetByText("New folder / path", new() { Exact = true }).ClickAsync();
            await moveDialog.GetByRole(AriaRole.Textbox, new() { Name = "Destination folder", Exact = true }).FillAsync("/Linux/disk/");
            await moveDialog.GetByRole(AriaRole.Button, new() { Name = "Move", Exact = true }).ClickAsync();
            await Assertions.Expect(moveDialog).ToHaveCountAsync(0);
            await Assertions.Expect(dialog.Locator(".script-editor-location")).ToContainTextAsync("/Linux/disk/");
            await Assertions.Expect(dialog.GetByRole(AriaRole.Textbox, new() { Name = "Script name", Exact = true })).ToHaveValueAsync("Full screen draft.ps1");
            await Assertions.Expect(fullEditor.Locator(".view-lines")).ToContainTextAsync("fullscreen_draft_marker");
            Assert.Equal("/Linux/disk/", scripts.LastUpdate!.FolderPath); Assert.Null(scripts.LastUpdate.Name); Assert.Null(scripts.LastUpdate.Content);
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Exit full screen", Exact = true }).ClickAsync();

            await Assertions.Expect(dialog).ToHaveCountAsync(0);
            await Assertions.Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Script name", Exact = true })).ToHaveValueAsync("Full screen draft.ps1");
            await Assertions.Expect(editor.Locator(".view-lines")).ToContainTextAsync("fullscreen_draft_marker");
            var restoredInput = EditorInput(editor);
            await restoredInput.PressAsync("ControlOrMeta+End");
            await restoredInput.PressSequentiallyAsync(" editable_again");
            await Assertions.Expect(editor.Locator(".view-lines")).ToContainTextAsync("editable_again");
            await Assertions.Expect(page.GetByTestId("script-editor-save")).ToBeEnabledAsync();
            await CaptureAsync(page, evidence, $"script-editor-returned-{suffix}");
            Assert.Empty(errors);
            Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
            Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth + 1"), "Script workspace must not overflow horizontally.");
        }
        catch
        {
            await CaptureAsync(page, evidence, $"script-editor-failure-{suffix}");
            throw;
        }
    }

    private static ILocator EditorInput(ILocator editor) => editor.GetByRole(AriaRole.Textbox, new() { Name = "Editor content", Exact = true });

    private static async Task ReplaceContentAsync(ILocator editor, string content)
    {
        var input = EditorInput(editor);
        await input.PressAsync("ControlOrMeta+A");
        await input.PressAsync("Backspace");
        await input.PressSequentiallyAsync(content);
        await Assertions.Expect(editor.Locator(".view-lines")).ToContainTextAsync(content);
    }

    private static Task CaptureAsync(IPage page, string root, string name) => page.ScreenshotAsync(new()
    {
        Path = Path.Combine(root, name + ".png"), FullPage = true, Animations = ScreenshotAnimations.Disabled
    });
}
