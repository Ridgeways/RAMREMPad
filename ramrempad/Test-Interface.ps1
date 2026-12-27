#requires -Version 7.4
using namespace Microsoft.CodeAnalysis.CSharp.Syntax

# Use the same active C# branches as the application. Build.ps1 passes its parsed
# trees. Running this file directly needs neither a build nor a user profile.
[CmdletBinding()]
param([object[]] $Trees)

$ErrorActionPreference = 'Stop'
if (!$PSBoundParameters.ContainsKey('Trees')) {
    Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
    Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
    $shared = Join-Path (Split-Path -Parent $PSScriptRoot) 'weasel-lab'
    $paths = @($shared, (Join-Path $PSScriptRoot 'system-input'))
    $files = @(Get-ChildItem -LiteralPath $paths -File -Filter '*.cs')
    $files += Get-Item -LiteralPath (Join-Path $PSScriptRoot 'Program.cs'), (Join-Path $PSScriptRoot 'AssemblyInfo.cs')
    $Trees = foreach ($file in $files) {
        [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText(
            [IO.File]::ReadAllText($file.FullName), $null, $file.FullName)
    }
}
if (!$Trees.Count) { throw '没有可检查的 C# 源码。' }

$issues = [Collections.Generic.List[string]]::new()
function Add-InterfaceIssue($Node, [string] $Reason) {
    $span = $Node.GetLocation().GetLineSpan()
    $issues.Add(('{0}({1}) {2}' -f [IO.Path]::GetFileName($span.Path), ($span.StartLinePosition.Line + 1), $Reason))
}

function Test-VisibleCaption($Expression) {
    foreach ($token in $Expression.DescendantTokens()) {
        if ($token.Parent -isnot [LiteralExpressionSyntax] -and
            $token.Parent -isnot [InterpolatedStringTextSyntax]) { continue }
        $value = $token.ValueText
        if ($value -match '(?<![A-Za-z0-9])(?:F[89]|[左右]\s*Alt)(?![A-Za-z0-9])') {
            Add-InterfaceIssue $Expression '可改绑的按键要从当前配置读取。'
            return
        }
        if ($value -cmatch '(?<![A-Za-z0-9])(?:RAM|REM)(?![A-Za-z0-9])') {
            Add-InterfaceIssue $Expression '常规控件用功能名，避免内部缩写。'
            return
        }
    }
}

function Test-DataLabel([string] $File, $Assignment) {
    # An exception belongs to one particular data label, not its entire window.
    $creation = $Assignment.Parent.Parent
    if ($creation -isnot [ObjectCreationExpressionSyntax] -or $creation.Type.ToString() -cne 'Label') { return $false }
    $parent = $creation.Parent
    if ($parent -is [EqualsValueClauseSyntax] -and $parent.Parent -is [VariableDeclaratorSyntax]) {
        $slot = $parent.Parent.Identifier.ValueText
    } elseif ($parent -is [AssignmentExpressionSyntax]) {
        $slot = $parent.Left.ToString()
    } elseif ($parent -is [ArrowExpressionClauseSyntax] -and $parent.Parent -is [LocalFunctionStatementSyntax]) {
        $slot = $parent.Parent.Identifier.ValueText
    } else { return $false }
    $owner = $creation.Ancestors() | Where-Object { $_ -is [BaseMethodDeclarationSyntax] } | Select-Object -First 1
    return $owner -and "$File/$($owner.Identifier.ValueText)/$slot" -cin @(
        'CandidatePopup.cs/AddRow/row', 'TypingWindow.cs/TypingWindow/status',
        'TypingWindow.InputOptions.cs/DraftShapeTableEditor/status',
        'TypingWindow.Statistics.cs/CreateDraftCloudUsageCard/Cell'
    )
}

foreach ($tree in $Trees) {
    $name = [IO.Path]::GetFileName($tree.FilePath)
    $text = $tree.ToString()
    # Skip unrelated syntax trees. A match only selects syntax to inspect,
    # so comments, smoke-test assertions and inactive lab code do not count.
    $tips = $text -cmatch 'ToolTip|AutoEllipsis|draftTabPathTip|paths\s*\??\.\s*Show'
    $captions = $text -match 'F[89]|Alt|RAM|REM|\\[uUx][0-9a-fA-F]'
    $strips = $text -cmatch 'ToolStrip|MenuStrip|DraftContextMenu|StyleDraftDropDown'
    if (!$tips -and !$captions -and !$strips) { continue }
    $root = $tree.GetRoot()
    foreach ($a in [Linq.Enumerable]::OfType[AssignmentExpressionSyntax]($root.DescendantNodes())) {
        $key = $a.Left.GetLastToken().ValueText
        if ($captions -and $key -cin 'Text','ShortcutKeyDisplayString') { Test-VisibleCaption $a.Right }
        if (!$tips) { continue }
        if ($key -cnotin 'ShowItemToolTips','ShowNodeToolTips','ShowToolTips','AutoToolTip','ToolTipText','AutoEllipsis') { continue }
        $value = $a.Right.ToString()
        if ($key -cin 'ShowItemToolTips','ShowNodeToolTips','ShowToolTips','AutoToolTip' -and $value -cne 'false') {
            Add-InterfaceIssue $a '菜单、按钮和列表不能自动弹出操作说明。'
        }
        if ($key -ceq 'ToolTipText' -and $value -cnotin 'null','""','string.Empty') {
            Add-InterfaceIssue $a '请删除悬停教学，保留必要的读屏信息。'
        }
        if ($key -ceq 'AutoEllipsis' -and $value -cne 'false' -and !(Test-DataLabel $name $a)) {
            Add-InterfaceIssue $a 'AutoEllipsis 可能生成原生提示。用布局或绘制省略号。'
        }
    }

    if ($tips) {
        foreach ($id in [Linq.Enumerable]::OfType[IdentifierNameSyntax]($root.DescendantNodes())) {
            $word = $id.Identifier.ValueText
            if ($word -cnotin 'ToolTip','DraftToolTip','SetToolTip','Show') { continue }
            $parent = $id.Parent
            if ($word -ceq 'ToolTip') {
                if ($name -ceq 'DraftToolTip.cs' -and $parent -is [SimpleBaseTypeSyntax]) { continue }
                Add-InterfaceIssue $id '不要另建系统悬停框。'
            } elseif ($word -ceq 'DraftToolTip') {
                if ($name -ceq 'TypingWindow.Tabs.cs' -and
                    (($parent -is [VariableDeclarationSyntax] -and $parent.Variables[0].Identifier.ValueText -ceq 'draftTabPathTip') -or
                     ($parent.Parent -is [AssignmentExpressionSyntax] -and $parent.Parent.Left.ToString() -ceq 'draftTabPathTip'))) { continue }
                if ($name -ceq 'ApplicationDocumentLibrary.cs' -and $parent -is [VariableDeclarationSyntax] -and
                    $parent.Variables[0].Identifier.ValueText -ceq 'paths') { continue }
                Add-InterfaceIssue $id '自绘悬停框仅供显示文件和程序路径。'
            } elseif ($word -ceq 'SetToolTip') {
                $call = $parent.Parent
                if ($call -is [InvocationExpressionSyntax] -and $call.ArgumentList.Arguments.Count -eq 2 -and
                    !$call.ArgumentList.Arguments[1].NameColon -and
                    $call.ArgumentList.Arguments[1].Expression.ToString() -cin 'null','""','string.Empty') { continue }
                $method = $id.Ancestors() | Where-Object { $_ -is [MethodDeclarationSyntax] } | Select-Object -First 1
                if ($name -ceq 'ApplicationDocumentLibrary.cs' -and $method.Identifier.ValueText -ceq 'SetPathHint' -and
                    $call.ToString() -cmatch '^paths\.SetToolTip\(\s*field\s*,\s*path\s*\)$' -and
                    $method.ToString().Contains('Path.IsPathFullyQualified(')) { continue }
                Add-InterfaceIssue $id '不得为常规控件设置悬停说明。'
            } elseif ($word -ceq 'Show') {
                $target = if ($parent -is [MemberAccessExpressionSyntax]) { $parent.Expression }
                    elseif ($parent -is [MemberBindingExpressionSyntax] -and $parent.Parent.Parent -is [ConditionalAccessExpressionSyntax]) {
                        $parent.Parent.Parent.Expression
                    }
                if (!$target -or $target.GetLastToken().ValueText -cnotin 'draftTabPathTip','paths') { continue }
                if ($name -ceq 'TypingWindow.Tabs.cs' -and $parent.ToString() -ceq 'draftTabPathTip.Show' -and
                    $parent.Parent.ArgumentList.Arguments.Count -gt 0 -and
                    $parent.Parent.ArgumentList.Arguments[0].Expression.ToString() -ceq 'tab.Path') { continue }
                Add-InterfaceIssue $id '不要把操作说明放进路径提示框。'
            }
        }
    }

    if ($text.Contains('StyleDraftDropDown')) {
        foreach ($method in [Linq.Enumerable]::OfType[MethodDeclarationSyntax]($root.DescendantNodes())) {
            if ($method.Identifier.ValueText -cne 'StyleDraftDropDown') { continue }
            $menu = $method.ParameterList.Parameters[0].Identifier.ValueText
            $disabled = $method.Body.Statements | Where-Object {
                $_ -is [ExpressionStatementSyntax] -and $_.Expression -is [AssignmentExpressionSyntax] -and
                $_.Expression.Left.ToString() -ceq "$menu.ShowItemToolTips" -and $_.Expression.Right.ToString() -ceq 'false'
            }
            if (!$disabled) { Add-InterfaceIssue $method '共用菜单样式必须关闭 ShowItemToolTips。' }
        }
    }

    if ($captions -and $text -cmatch 'DocumentButton|DocumentLabel') {
        foreach ($call in [Linq.Enumerable]::OfType[InvocationExpressionSyntax]($root.DescendantNodes())) {
            $methodName = $call.Expression.GetLastToken().ValueText
            if ($methodName -cnotin 'DocumentButton','DocumentLabel') { continue }
            if ($call.ArgumentList.Arguments.Count -gt 1) { Test-VisibleCaption $call.ArgumentList.Arguments[1].Expression }
        }
    }

    if ($strips -or ($captions -and $text.Contains('DraftCardButton'))) {
        foreach ($creation in [Linq.Enumerable]::OfType[BaseObjectCreationExpressionSyntax]($root.DescendantNodes())) {
            if ($creation -is [ObjectCreationExpressionSyntax]) {
                $type = $creation.Type.GetLastToken().ValueText
            } elseif ($creation.Parent.Parent.Parent -is [VariableDeclarationSyntax]) {
                $type = $creation.Parent.Parent.Parent.Type.GetLastToken().ValueText
            } else { continue }
            if ($captions -and $type -cin 'ToolStripMenuItem','DraftCardButton' -and $creation.ArgumentList.Arguments.Count) {
                Test-VisibleCaption $creation.ArgumentList.Arguments[0].Expression
            }
            if ($type -cnotin 'ToolStrip','ContextMenuStrip','MenuStrip','ToolStripDropDown','ToolStripDropDownMenu','DraftContextMenu') { continue }
            $explicit = $creation.Initializer.Expressions | Where-Object {
                $_ -is [AssignmentExpressionSyntax] -and $_.Left.ToString() -ceq 'ShowItemToolTips' -and $_.Right.ToString() -ceq 'false'
            }
            if ($explicit) { continue }
            $variable = if ($creation.Parent -is [AssignmentExpressionSyntax]) {
                $creation.Parent.Left.ToString()
            } else { $creation.Parent.Parent.Identifier.ValueText }
            $block = $creation.Ancestors() | Where-Object { $_ -is [BlockSyntax] } | Select-Object -First 1
            if ($variable -and $block) {
                $styled = [Linq.Enumerable]::OfType[InvocationExpressionSyntax]($block.DescendantNodes()) | Where-Object {
                    $_.SpanStart -gt $creation.SpanStart -and $_.Expression.GetLastToken().ValueText -ceq 'StyleDraftDropDown' -and
                    $_.ArgumentList.Arguments.Count -and $_.ArgumentList.Arguments[0].Expression.ToString() -ceq $variable
                }
                $disabled = [Linq.Enumerable]::OfType[AssignmentExpressionSyntax]($block.DescendantNodes()) | Where-Object {
                    $_.SpanStart -gt $creation.SpanStart -and $_.Left.ToString() -ceq "$variable.ShowItemToolTips" -and $_.Right.ToString() -ceq 'false'
                }
                if ($styled -or $disabled) { continue }
            }
            Add-InterfaceIssue $creation '请使用共用菜单样式或显式关闭 ShowItemToolTips。'
        }
    }
}
if ($issues.Count) { throw ("界面检查失败" + [Environment]::NewLine + ($issues -join [Environment]::NewLine)) }
if (!$PSBoundParameters.ContainsKey('Trees')) { Write-Host "界面源码检查通过，已检查 $($Trees.Count) 个文件。" }
