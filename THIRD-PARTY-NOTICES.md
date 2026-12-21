# Third-party notices

DriveLink is licensed under the GNU AGPL-3.0 (see [LICENSE](LICENSE)), Copyright (C)
2026 Cyclone Software. It uses and, in its installer and
self-contained build, redistributes the components below under their own licenses.

| Component | Version | License | Source |
|---|---|---|---|
| WinFsp (installer and `winfsp.net` / `winfsp-msil.dll`) | 2.1.25156 | GPLv3 with FLOSS exception | https://github.com/winfsp/winfsp |
| SSH.NET | 2026.0.0 | MIT | https://github.com/sshnet/SSH.NET |
| BouncyCastle.Cryptography (via SSH.NET) | 2.7.0 | MIT | https://github.com/bcgit/bc-csharp |
| Microsoft.Extensions.Logging.Abstractions (via SSH.NET) | 8.0.3 | MIT | https://github.com/dotnet/runtime |
| CommunityToolkit.Mvvm | 8.4.0 | MIT | https://github.com/CommunityToolkit/dotnet |
| .NET 10 runtime and Windows Desktop runtime, including System.Text.Json (self-contained publish) | 10.0.16 or later | MIT | https://github.com/dotnet/runtime, https://github.com/dotnet/wpf, https://github.com/dotnet/winforms |

Test fixtures under `tests/DriveLink.Import.Tests/Fixtures/SshNet/` come from SSH.NET
and keep its MIT license in `SSH.NET-LICENSE.txt`.

## WinFsp

WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos
<https://github.com/winfsp/winfsp>

WinFsp is licensed under GPLv3 with a special exception for free and open-source
software. DriveLink relies on that exception to link with `winfsp-msil.dll` and to
redistribute the unmodified WinFsp installer. The exception applies only while the
software:

1. is distributed under a license meeting the Free Software Definition or the Open
   Source Definition (DriveLink uses the GNU AGPL-3.0);
2. shows the WinFsp copyright notice above and a link to the WinFsp repository in its
   user interface (DriveLink's About window) and in user-facing documentation;
3. is not linked or distributed with proprietary (non-FLOSS) software.

**If you redistribute a modified or rebranded DriveLink under a proprietary license,
including a commercial licence from Cyclone Software instead of the AGPL-3.0, or bundle
it with proprietary software, the WinFsp exception no longer covers you.**
You then need GPLv3 compliance or a commercial WinFsp license from its author. Keep
the WinFsp notice in the About window in any build you distribute.

The full WinFsp license is in `License.txt` in the WinFsp installation directory and
in the WinFsp repository.
