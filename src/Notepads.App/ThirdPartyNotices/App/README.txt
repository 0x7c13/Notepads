Notepads application dependency notices
======================================

This directory preserves the license and notice files available in the ten
direct NuGet dependencies selected by Directory.Packages.props, and the MIT
notice for copied Windows Community Toolkit controls/helpers. It supplements
the editor and Markdown notices in the parent ThirdPartyNotices directory.

Inventory.json records exact package versions, archive hashes, original file
paths/URLs, repository metadata when supplied by a package, and SHA-256 hashes
of the retained files. Package nuspec and nupkg.sha512 files are retained as
provenance. License and notice files are copied without editing their bytes.
An included package-wide NOTICE may mention build-time or unrelated package
components; retaining it does not mean every component is shipped by Notepads.

UTF.Unknown 2.8.0 declares MPL-1.1 in its nuspec. Its original README also offers
GPL-2.0-or-later or LGPL-2.1-or-later alternatives. All three upstream license
texts are retained from the exact repository commit declared by the package:
4654fbf0cdb47705e74a2c74bae20d486eb23fa8. Unmodified upstream source is at:
https://github.com/CharsetDetector/UTF-unknown/tree/4654fbf0cdb47705e74a2c74bae20d486eb23fa8

Microsoft.Services.Store.Engagement includes the original SDK License.rtf and
Redist.txt. These are package terms, not a replacement with a generic MIT text.

Win2D binary license source
---------------------------

Win2D.uwp 1.28.3 contains no license text. Its nuspec points to the Microsoft
Win2D binary EULA URL, which now redirects to a generic Microsoft Learn page.
The original Microsoft-hosted page was recovered from an Internet Archive
capture and is retained byte-for-byte as
Win2D.uwp/Microsoft-Win2D-EULA-2014.html. Its title and terms identify it as
the Microsoft Win2D license; Inventory.json records the original URL, capture
timestamp, and hash. The source repository's MIT license is not substituted.
Win2D.uwp/BINARY-LICENSE-STATUS.txt records this provenance and limitation.

The copied DispatcherQueueHelper.cs and ThemeListener.cs headers identify
WindowsCommunityToolkit commit 8464f8e5263686c1484732bdea86ebba3f30a075. The
retained WindowsCommunityToolkit.Source/License.md comes from that commit.
DropShadowPanel, GridSplitter and InAppNotification headers identify master
URLs without a historical revision. SetsView files carry the .NET Foundation
MIT header but do not identify an upstream URL. Inventory.json records these
limits rather than assigning the helper commit to every copied control.
Related XAML files are included in the local file inventory as companions;
their original upstream revisions have not been reconstructed.
