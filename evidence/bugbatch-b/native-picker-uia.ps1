# 在由验收脚本创建的独立桌面中用 Windows UI Automation 调用实际控件。
param([Parameter(Mandatory)][string]$Request)
$ErrorActionPreference = 'Stop'
$requestData = Get-Content -LiteralPath $Request -Encoding UTF8 -Raw | ConvertFrom-Json
try {
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
    $scope = [Windows.Automation.TreeScope]::Descendants
    $root = [Windows.Automation.AutomationElement]::FromHandle([IntPtr][long]$requestData.hwnd)
    if ($root.Current.ProcessId -ne $requestData.pid) { throw '窗口 PID 与本次启动不一致。' }

    function Find-Control([string]$automationId) {
        $condition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::AutomationIdProperty, $automationId)
        $root.FindFirst($scope, $condition)
    }
    function Invoke-Control($control) {
        if ($null -eq $control -or !$control.Current.IsEnabled) { throw '目标控件不存在或不可用。' }
        $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }

    $target = $null
    if ($requestData.id) {
        $target = Find-Control $requestData.id
        if ($null -eq $target) { throw ('未找到控件 ' + $requestData.id) }
    }
    switch ($requestData.action) {
        'invoke' { Invoke-Control $target }
        'confirm' {
            # Windows 公共选择器里 1148 是文件名组合框，1001 通常是其可编辑子控件。
            $nameField = Find-Control '1148'
            if ($null -eq $nameField) { throw '未找到系统选择器文件名字段（1148）。' }
            $editCondition = [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::ControlTypeProperty,
                [Windows.Automation.ControlType]::Edit)
            $edit = if ($nameField.Current.ControlType -eq [Windows.Automation.ControlType]::Edit) {
                $nameField
            } else { $nameField.FindFirst($scope, $editCondition) }
            if ($null -eq $edit) { throw '未找到系统选择器的编辑框。' }
            $value = $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
            $value.SetValue([string]$requestData.text)
            if ($value.Current.Value -ne $requestData.text) { throw '系统选择器没有接收样本路径。' }
            Invoke-Control (Find-Control '1')
        }
        'cancel' { Invoke-Control (Find-Control '2') }
    }
    $items = @()
    if ($requestData.action -eq 'inspect') {
        $elements = if ($null -eq $target) {
            $root.FindAll($scope, [Windows.Automation.Condition]::TrueCondition)
        } else { @($target) }
        $items = @(foreach ($item in $elements) {
            $state = $item.Current
            @{id=$state.AutomationId; name=$state.Name; type=$state.ControlType.ProgrammaticName;
              enabled=$state.IsEnabled; visible=!$state.IsOffscreen}
        })
    }
    $response = @{title=$root.Current.Name; items=$items}
    [IO.File]::WriteAllText($requestData.response, ($response | ConvertTo-Json -Depth 5 -Compress))
} catch {
    $response = @{error=$_.ToString(); line=$_.InvocationInfo.ScriptLineNumber}
    [IO.File]::WriteAllText($requestData.response, ($response | ConvertTo-Json -Compress))
    exit 1
}
