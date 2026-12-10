[CmdletBinding()]
param([string]$WindowTitle = 'Studio')
$source = @'
using System;
public static class X {}
'@
"ok"
