# PSReadLine

> This is a fork of [PowerShell/PSReadLine](https://github.com/PowerShell/PSReadLine) that adds interactive editing features inspired by [Fish](https://fishshell.com/) and fixes several terminal ergonomics issues on Windows and Linux.

## Why This Fork Exists

Upstream `PSReadLine` provides a great foundation for PowerShell line editing, and several of the features added here have long-standing open feature requests upstream that haven't been implemented yet (such as live valid/invalid command highlighting). This fork explores and implements those interactive features natively in `PSReadLine`.

Most of the code added in this fork was written with AI assistance (primarily **Gemini 4 Neon**, with smaller parts by **Claude Opus 4.6**).

## Added Features

* **Invalid command highlighting (`InvalidCommand` color):** Highlights commands that do not exist on `PATH`, in auto-loadable `PSModulePath` module manifests, or in the current PowerShell session as you type, using async background indexes and cached validation.
* **Fish-style inline autosuggestions & live auto-casing (`-AutoCaseCorrection`):**
  * Displays live visual canonical casing while typing for commands, cmdlet parameters, command-name arguments (`help`, `Get-Help`, `Get-Command`), and paths (without mutating path arguments unless accepted, and snapping back immediately if you type a disagreeing uppercase character).
  * Uses Fish's 5-tier priority (exact-case history → exact-case live completion → case-insensitive history → smart-case/case-insensitive completion) with CWD-aware history validation (filtering out stale `cd` targets, missing commands, and non-existent local paths) and `(Fallback)` predictor plugin deference to history.
  * Provides zero-latency inline completion fallback for never-run commands, PowerShell cmdlet/function parameters, `$variable` / `$env:` names, static `Enum`/`[ValidateSet]` values, spaced/quoted paths (auto-quoted on accept), and unique single-child directory chain descent for `cd`.
* **Multi-line inline predictions:** Predicts, renders (dimmed with continuation prompts and terminal-height truncation), accepts, and continues full multi-line history commands across lines, while also extracting complete standalone commands from inside multi-line history blocks.
* **Valid path underlining (`-UnderlineValidPaths`):** Underlines existing file and directory path arguments while typing.
* **Paged & filterable completion menu:** Paged description layout with small-terminal overflow handling, plus live in-menu filtering across item names and descriptions with matched-substring highlighting.
* **Fuzzy history search (`-HistorySearchFuzzy`):** Substring/fuzzy matching for `HistorySearchBackward` and `HistorySearchForward`.
* **Quote-pair aware deletion:** `Ctrl+W`, `Alt+Backspace`, and `Backspace` clean up matching dangling closing quotes when deleting across an opening quote.
* **Path-component movement & kill functions:** Adds Fish-style `BackwardPathComponent`, `ForwardPathComponent`, `BackwardKillPathComponent`, and `KillPathComponent` functions that break on path and shell delimiters (`/`, `\`, `=`, `:`, `@`, etc.) while keeping `.`, `-`, `_`, and `~` together.
* **Fish-style undo & redo:** Coalesces consecutive typed characters on ASCII space boundaries (`echo hello world` → `"echo"`, `" hello"`, `" world"`) in Emacs/Windows modes while preserving Vi's modal undo grouping, restores the pre-undo cursor position on `Redo`, and keeps deletions, kills, predictions, completions, and pastes as standalone undo steps.
* **Bracketed Paste Mode & multi-line paste protection (`-EnableBracketedPaste`):** Enables DECSET 2004 bracketed paste and coalesces Windows ConPTY unbracketed paste bursts (including `AltGr` characters and multi-chunk pastes) into a single undoable edit without prematurely executing lines, triggering completion, or breaking `Shift`/type-ahead.
* **Block auto-indent & auto-outdent (`-AutoIndent`):** Indents continuation lines inside open `{`, `@{`, `(`, `@(`, and `$(` blocks (ignoring strings and comments), outdents on `}` / `)`, and supports 4-space soft-tab `Backspace`.
* **Smart auto-pairs (`-AutoPair`):** AST-aware auto-pairing for `()`, `[]`, `{}`, `''`, and `""` with balanced skip-over, empty-pair `Backspace`, split-brace `Enter` into indented blocks, visual-selection wrapping, and guards against pairing inside strings/comments or before word characters.
* **Wayland clipboard support:** Uses `wl-paste` / `wl-copy` when `WAYLAND_DISPLAY` is set on Linux, falling back to `xclip` and `xsel`.
* **OSC 133;C prompt mark (`-EmitOsc133Marks`):** Emits `\x1b]133;C\x1b\\` on `AcceptLine` for terminal shell integration.
* **Extended Unix key decoding:** Decodes xterm `modifyOtherKeys` and CSI u sequences (`Shift+Enter`, `Ctrl+Enter`, `Ctrl+Backspace`) and normalizes cooked-mode LF (`0x0A`) so type-ahead commands queued during native processes execute immediately on Linux/macOS.
* **Live Unix terminal resize handling:** Redraws the prompt immediately on `SIGWINCH` on Linux/macOS without waiting for a keypress.

## Additional Options

```powershell
Set-PSReadLineOption `
    -HistorySearchFuzzy `
    -AutoCaseCorrection `
    -UnderlineValidPaths `
    -EnableBracketedPaste `
    -AutoIndent `
    -AutoPair `
    -EmitOsc133Marks `
    -Colors @{ InvalidCommand = '#f38ba8' }
```

| Option | Default | Description |
| :--- | :--- | :--- |
| `-Colors @{ InvalidCommand = ... }` | `Red` | Color for commands not found on `PATH`, in `PSModulePath` manifests, or in the session |
| `-HistorySearchFuzzy` | `$false` | Enable fuzzy/substring matching in history search |
| `-AutoCaseCorrection` | `$true` | Enable Fish-style live visual auto-casing, 5-tier CWD-validated history priority, and inline completion fallback |
| `-UnderlineValidPaths` | `$true` | Underline existing file and directory paths while typing |
| `-EnableBracketedPaste` | `$true` | Enable bracketed paste and multi-line paste burst protection |
| `-AutoIndent` | `$true` | Auto-indent open blocks on newline and outdent on `}` / `)` |
| `-AutoPair` | `$true` | Smart AST-aware auto-pairing for brackets and quotes |
| `-EmitOsc133Marks` | `$false` | Emit OSC `133;C` on `AcceptLine` |

### Additional Bindable Functions

```powershell
Set-PSReadLineKeyHandler -Chord Ctrl+w          -Function BackwardKillPathComponent
Set-PSReadLineKeyHandler -Chord Ctrl+Delete     -Function KillPathComponent
Set-PSReadLineKeyHandler -Chord Ctrl+LeftArrow  -Function BackwardPathComponent
Set-PSReadLineKeyHandler -Chord Ctrl+RightArrow -Function ForwardPathComponent
```

## Building & Installing From Source

Installing `PSReadLine` from PowerShell Gallery installs upstream `PSReadLine`, not this fork. To build and install locally (requires the .NET 8 SDK and `InvokeBuild`):

```powershell
.\build.ps1 -Configuration Release

# Windows
Copy-Item -Recurse -Force .\bin\Release\PSReadLine\* "$HOME\Documents\PowerShell\Modules\PSReadLine\"

# Linux / macOS
Copy-Item -Recurse -Force ./bin/Release/PSReadLine/* "$HOME/.local/share/powershell/Modules/PSReadLine/"
```

Licensed under the [2-Clause BSD License](License.txt).

---

# Upstream PSReadLine Documentation

This module replaces the command line editing experience of PowerShell for versions 3 and up.
It provides:

* Syntax coloring
* Simple syntax error notification
* A good multi-line experience (both editing and history)
* Customizable key bindings
* Cmd and emacs modes (neither are fully implemented yet, but both are usable)
* Many configuration options
* Bash style completion (optional in Cmd mode, default in Emacs mode)
* Bash/zsh style interactive history search (CTRL-R)
* Emacs yank/kill ring
* PowerShell token based "word" movement and kill
* Undo/redo
* Automatic saving of history, including sharing history across live sessions
* "Menu" completion (somewhat like Intellisense, select completion with arrows) via Ctrl+Space

The "out of box" experience is meant to be very familiar to PowerShell users - there should be no need to learn any new key strokes.

Some good resources about `PSReadLine`:

- Keith Hill wrote a [great introduction](https://rkeithhill.wordpress.com/2013/10/18/psreadline-a-better-line-editing-experience-for-the-powershell-console/) (2013) to `PSReadLine`.
- Ed Wilson (Scripting Guy) wrote a [series](https://devblogs.microsoft.com/scripting/tag/psreadline/) (2014-2015) on `PSReadLine`.
- John Savill has a [video](https://www.youtube.com/watch?v=Q11sSltuTE0) (2021) covering installation, configuration, and tailoring `PSReadLine` to your liking.

## Installation and Upgrading

You will need the `1.6.0` or a higher version of [`PowerShellGet`](https://learn.microsoft.com/en-us/powershell/gallery/powershellget/install-powershellget) to install or upgrade to the latest prerelease version of `PSReadLine`.

PowerShell 6+ already has a higher version of `PowerShellGet` built-in.
However, Windows PowerShell 5.1 ships an older version of `PowerShellGet` which doesn't support installing prerelease modules.
So, Windows PowerShell users need to install the latest `PowerShellGet` (if not yet) by running the following commands from an elevated Windows PowerShell session:

```powershell
Install-Module -Name PowerShellGet -Force; exit
```

After installing `PowerShellGet`, you install or upgrade to the latest prerelease version of `PSReadLine` by running

```powershell
Install-Module PSReadLine -Repository PSGallery -Scope CurrentUser -AllowPrerelease -Force
```

If you only want to get the latest stable version, run:

```powershell
Install-Module PSReadLine -Repository PSGallery -Scope CurrentUser -Force
```

>[!NOTE] Prerelease versions will have newer features and bug fixes, but may also introduce new issues.

## Usage

To use Emacs key bindings, you can use:

```powershell
Set-PSReadLineOption -EditMode Emacs
```

To view the current key bindings:

```powershell
Get-PSReadLineKeyHandler
```

There are many configuration options, see the options to `Set-PSReadLineOption`.
`PSReadLine` has help for its cmdlets as well as an `about_PSReadLine` topic - see those topics for more detailed help.

To set your own custom keybindings, use the cmdlet `Set-PSReadLineKeyHandler`.
For example, for a better history experience, try:

```powershell
Set-PSReadLineKeyHandler -Key UpArrow -Function HistorySearchBackward
Set-PSReadLineKeyHandler -Key DownArrow -Function HistorySearchForward
```

With these bindings, up arrow/down arrow will work like PowerShell/cmd if the current command line is blank.
If you've entered some text though, it will search the history for commands that start with the currently entered text.

To enable bash style completion without using Emacs mode, you can use:

```powershell
Set-PSReadLineKeyHandler -Key Tab -Function Complete
```

Here is a more interesting example of what is possible:

```powershell
Set-PSReadLineKeyHandler -Chord '"',"'" `
                         -BriefDescription SmartInsertQuote `
                         -LongDescription "Insert paired quotes if not already on a quote" `
                         -ScriptBlock {
    param($key, $arg)

    $line = $null
    $cursor = $null
    [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref]$line, [ref]$cursor)

    if ($line.Length -gt $cursor -and $line[$cursor] -eq $key.KeyChar) {
        # Just move the cursor
        [Microsoft.PowerShell.PSConsoleReadLine]::SetCursorPosition($cursor + 1)
    }
    else {
        # Insert matching quotes, move cursor to be in between the quotes
        [Microsoft.PowerShell.PSConsoleReadLine]::Insert("$($key.KeyChar)" * 2)
        [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref]$line, [ref]$cursor)
        [Microsoft.PowerShell.PSConsoleReadLine]::SetCursorPosition($cursor - 1)
    }
}
```

In this example, when you type a single quote or double quote, there are two things that can happen.
If the character following the cursor is not the quote typed, then a matched pair of quotes is inserted and the cursor is placed inside the the matched quotes.
If the character following the cursor is the quote typed, the cursor is simply moved past the quote without inserting anything.
If you use `VSCode`, `Resharper`, or another smart editor, this experience will be familiar.

Note that with the handler written this way, it correctly handles Undo - both quotes will be undone with one undo.

The [sample profile file](https://github.com/PowerShell/PSReadLine/blob/master/PSReadLine/SamplePSReadLineProfile.ps1) has a bunch of great examples to check out.  This file is included when `PSReadLine` is installed.

See the public methods of `[Microsoft.PowerShell.PSConsoleReadLine]` to see what other built-in functionality you can modify.

If you want to change the command line in some unimplmented way in your custom key binding, you can use the methods:

```powershell
[Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState
[Microsoft.PowerShell.PSConsoleReadLine]::Insert
[Microsoft.PowerShell.PSConsoleReadLine]::Replace
[Microsoft.PowerShell.PSConsoleReadLine]::SetCursorPosition
```

## Developing and Contributing

Please see the [Contribution Guide][] for how to develop and contribute.

### Building

To build `PSReadLine` on Windows, Linux, or macOS,
you must have the following installed:

* .NET 6.0 or [a newer version](https://www.microsoft.com/net/download)
* The PowerShell modules `InvokeBuild` and `platyPS`

The build script `build.ps1` can be used to bootstrap, build and test the project.

* Bootstrap: `./build.ps1 -Bootstrap`
* Build: `./build.ps1 -Configuration Debug`
* Test:
    * Targeting .NET 4.7.2 (Windows only): `./build.ps1 -Test -Configuration Debug -Framework net472`
    * Targeting .NET 6.0: `./build.ps1 -Test -Configuration Debug -Framework net6.0`

After build, the produced artifacts can be found at `<your-local-repo-root>/bin/Debug`.

In order to isolate your imported module to the one locally built, be sure to run 
`pwsh -NonInteractive -NoProfile` to not automatically load the default PSReadLine module installed.
Then, load the locally built PSReadLine module by `Import-Module <your-local-repo-root>/bin/Debug/PSReadLine/PSReadLine.psd1`.

## Change Log

The change log is available [here](https://github.com/PowerShell/PSReadLine/blob/master/PSReadLine/Changes.txt).

## Licensing

PSReadLine is licensed under the [2-Clause BSD License][].

## Code of Conduct

Please see our [Code of Conduct](.github/CODE_OF_CONDUCT.md) before participating in this project.

## Security Policy

For any security issues, please see our [Security Policy](.github/SECURITY.md).

[Contribution Guide]: https://github.com/PowerShell/PSReadLine/blob/master/.github/CONTRIBUTING.md
[2-Clause BSD License]: https://github.com/PowerShell/PSReadLine/blob/master/License.txt
