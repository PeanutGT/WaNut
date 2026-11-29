using WaNut.Core.Remote.Run;

namespace WaNut.Core.Remote.Files;

/// <summary>
/// The sh commands behind <see cref="RemoteVpsAdapter"/>. Every path goes through <see cref="RemoteShell"/>, and each
/// command first checks that the server folder is still the one that was opened.
/// </summary>
public static class RemoteFileCommands
{
    /// <summary>The server folder doesn't exist (or can't be entered).</summary>
    public const int NoFolderExit = 3;

    /// <summary>A path to delete goes through a link that leaves the server folder.</summary>
    public const int OutsideExit = 4;

    /// <summary>Delete and replace folders: the folder has none of <see cref="WorkspaceRootGuard.Markers"/>. Archive: a target is missing.</summary>
    public const int MissingExit = 5;

    /// <summary>The folder's real path is no longer the one that was opened.</summary>
    public const int MovedExit = 6;

    /// <summary>Written to stderr by the delete command before <see cref="OutsideExit"/>, since xargs hides the exit code.</summary>
    public const string OutsideMarker = "WANUT-OUTSIDE";

    /// <summary>The user's real home, NUL, then the folder's real path. Exits with <see cref="NoFolderExit"/> when it doesn't exist.</summary>
    /// <param name="root">Absolute, or relative to the SSH user's home.</param>
    public static string Resolve(string root) =>
        Sh($"h=$(cd \"$HOME\" && pwd -P) || exit 1; cd {RemoteShell.Folder(root)} 2>/dev/null || exit {NoFolderExit}; " +
           "printf '%s\\0%s' \"$h\" \"$(pwd -P)\"");

    /// <summary>
    /// Deletes the paths read from stdin (NUL separated, relative to <paramref name="root"/>, already normalized). Refuses
    /// a folder without <see cref="WorkspaceRootGuard.Markers"/> and, before deleting anything in a batch, any path
    /// whose parent folder really lies outside <paramref name="root"/>. Paths that are gone are skipped.
    /// </summary>
    /// <param name="root">The real absolute path from <see cref="Resolve"/>.</param>
    public static string Delete(string root)
    {
        var quotedRoot = RemoteShell.Quote(root);

        // "$(... && echo x)" then "%??" keeps a trailing newline in a folder name from shortening the path.
        var perBatch =
            "for f; do " +
            "[ -e \"$f\" ] || [ -L \"$f\" ] || continue; " +
            "case $f in */*) d=${f%/*};; *) d=.;; esac; " +
            "real=$(cd -- \"$d\" && pwd -P && echo x) || { printf '" + OutsideMarker + "\\n' >&2; exit " + OutsideExit + "; }; real=${real%??}; " +
            $"case \"$real/\" in {quotedRoot}/*) ;; *) printf '{OutsideMarker}\\n' >&2; exit {OutsideExit};; esac; " +
            "done; " +
            "for f; do rm -rf -- \"$f\" || exit 1; done";

        return Sh(
            $"{Enter(root)}; " +
            $"{{ [ -f server.properties ] || [ -f eula.txt ] || [ -d libraries ]; }} || exit {MissingExit}; " +
            $"xargs -0 sh -c {RemoteShell.Quote(perBatch)} sh");
    }

    /// <summary>
    /// Packs <paramref name="targets"/> into a gzip-compressed tar at <paramref name="output"/>: written under
    /// <paramref name="temp"/> in the server folder's top level and renamed, so a cut-short pack never looks finished.
    /// </summary>
    public static string Archive(string root, IReadOnlyList<string> targets, string output, string temp)
    {
        var words = string.Join(' ', targets.Select(RemoteShell.Quote));
        var outputFolder = output.Contains('/') ? output[..output.LastIndexOf('/')] : ".";
        return Sh(
            $"{Enter(root)}; " +
            $"for f in {words}; do [ -e \"$f\" ] || exit {MissingExit}; done; " +
            $"trap {RemoteShell.Quote("rm -f -- " + RemoteShell.Quote(temp))} EXIT; " +
            $"mkdir -p -- {RemoteShell.Quote(outputFolder)} && " +
            $"tar -czf {RemoteShell.Quote(temp)} -- {words} && " +
            $"mv -f -- {RemoteShell.Quote(temp)} {RemoteShell.Quote(output)}");
    }

    /// <summary>Move: the file to move doesn't exist. Hash: a file to hash doesn't exist.</summary>
    public const int NotFoundExit = 7;

    /// <summary>Move: something already has the target's name.</summary>
    public const int ExistsExit = 8;

    /// <summary>The shell exits with this when a command (here sha512sum) isn't installed.</summary>
    public const int NoCommandExit = 127;

    /// <summary>
    /// Renames the file or folder <paramref name="from"/> to <paramref name="to"/> (relative, already normalized), creating the target's
    /// folder. Before anything changes, the source's folder and the target's nearest existing folder must really lie
    /// inside <paramref name="root"/>, so a link can't carry a file out of (or into) the server folder. Never replaces.
    /// </summary>
    /// <param name="root">The real absolute path from <see cref="Resolve"/>.</param>
    public static string Move(string root, string from, string to)
    {
        var quotedRoot = RemoteShell.Quote(root);
        var f = RemoteShell.Quote(from);
        var t = RemoteShell.Quote(to);
        var targetFolder = RemoteShell.Quote(to.Contains('/') ? to[..to.LastIndexOf('/')] : ".");

        // inside DIR: DIR's real path is the server folder or below it. "&& echo x" keeps a trailing newline.
        var inside =
            "inside() { r=$(cd -- \"$1\" && pwd -P && echo x) || return 1; r=${r%??}; " +
            $"case \"$r/\" in {quotedRoot}/*) return 0;; *) return 1;; esac; }}; ";
        return Sh(
            $"{Enter(root)}; {inside}f={f}; t={t}; td={targetFolder}; " +
            $"{{ [ -e \"$f\" ] || [ -L \"$f\" ]; }} || exit {NotFoundExit}; " +
            "case $f in */*) s=${f%/*};; *) s=.;; esac; " +
            "d=$td; while [ ! -d \"$d\" ]; do case $d in */*) d=${d%/*};; *) d=.;; esac; done; " +
            $"inside \"$s\" && inside \"$d\" || {{ printf '{OutsideMarker}\\n' >&2; exit {OutsideExit}; }}; " +
            $"{{ [ -e \"$t\" ] || [ -L \"$t\" ]; }} && exit {ExistsExit}; " +
            $"mkdir -p -- \"$td\" && inside \"$td\" || exit {OutsideExit}; " +
            "mv -- \"$f\" \"$t\"");
    }

    /// <summary>
    /// Prints the SHA-512 of each file (relative paths, passed as arguments after the script) on its own line, in order.
    /// Exits with <see cref="NotFoundExit"/> when one is missing and <see cref="NoCommandExit"/> without sha512sum.
    /// </summary>
    public static string Hash(string root, IReadOnlyList<string> files)
    {
        var perFile =
            "command -v sha512sum >/dev/null 2>&1 || exit " + NoCommandExit + "; " +
            "for f; do [ -f \"$f\" ] || exit " + NotFoundExit + "; h=$(sha512sum < \"$f\") || exit 1; printf '%s\\n' \"${h%% *}\"; done";
        return Sh($"{Enter(root)}; sh -c {RemoteShell.Quote(perFile)} sh {string.Join(' ', files.Select(RemoteShell.Quote))}");
    }

    /// <summary>Replace folders: the archive can't be unpacked, or holds none of the folders (or holds one as a link).</summary>
    public const int DamagedExit = 9;

    /// <summary>Replace folders: a folder is on another filesystem (a mount point), so it can't be swapped by renaming.</summary>
    public const int CrossDeviceExit = 10;

    /// <summary>
    /// Swaps the top-level <paramref name="names"/> (checked plain names) for the ones in the .tar.gz at
    /// <paramref name="archive"/>. Unpacks everything into <paramref name="stage"/> first and checks it, so a damaged
    /// archive changes nothing; refuses a folder that sits on another filesystem, since only a rename on one
    /// filesystem is quick and safe. Then moves the current folders into the stage, moves the new ones in, and deletes
    /// the stage. A failed move puts every old folder back. Every step happens inside <paramref name="root"/>.
    /// </summary>
    /// <param name="root">The real absolute path from <see cref="Resolve"/>.</param>
    /// <param name="stage">A new ".wanut-restore-..." name at the top of the server folder.</param>
    public static string ReplaceFolders(string root, string archive, IReadOnlyList<string> names, string stage)
    {
        // Index i stands for names[i] in marker file names, so no folder name is ever pasted into a path unquoted.
        var perName = names.Select((name, i) => (Name: RemoteShell.Quote(name), Index: i)).ToList();
        string Each(Func<string, int, string> body) => string.Concat(perName.Select(p => body(p.Name, p.Index)));

        var rollback =
            "rollback() { " +
            Each((n, i) => $"[ -e \"$st/in-{i}\" ] && rm -rf -- {n}; ") +
            Each((n, _) => $"if [ -e \"$st/old/\"{n} ] || [ -L \"$st/old/\"{n} ]; then rm -rf -- {n}; mv -- \"$st/old/\"{n} {n}; fi; ") +
            "exit 1; }; ";

        return Sh(
            $"{Enter(root)}; st={RemoteShell.Quote(stage)}; a={RemoteShell.Quote(archive)}; " +
            $"{{ [ -f server.properties ] || [ -f eula.txt ] || [ -d libraries ]; }} || exit {MissingExit}; " +
            $"[ -f \"$a\" ] || exit {NotFoundExit}; " +
            "dev=$(stat -c %d .) || exit 1; " +
            Each((n, _) => $"if [ -e {n} ]; then [ \"$(stat -c %d -- {n})\" = \"$dev\" ] || exit {CrossDeviceExit}; fi; ") +
            "mkdir -- \"$st\" && mkdir -- \"$st/new\" \"$st/old\" || exit 1; " +
            $"tar -xzf \"$a\" -C \"$st/new\" --no-same-owner || {{ rm -rf -- \"$st\"; exit {DamagedExit}; }}; " +
            "found=0; " +
            Each((n, _) => $"if [ -L \"$st/new/\"{n} ]; then rm -rf -- \"$st\"; exit {DamagedExit}; fi; [ -d \"$st/new/\"{n} ] && found=1; ") +
            $"[ $found = 1 ] || {{ rm -rf -- \"$st\"; exit {DamagedExit}; }}; " +
            rollback +
            Each((n, _) => $"if [ -e {n} ] || [ -L {n} ]; then mv -- {n} \"$st/old/\"{n} || rollback; fi; ") +
            Each((n, i) => $"if [ -d \"$st/new/\"{n} ]; then mv -- \"$st/new/\"{n} {n} && : > \"$st/in-{i}\" || rollback; fi; ") +
            "rm -rf -- \"$st\"; exit 0");
    }

    /// <summary>
    /// Deletes the whole server folder <paramref name="root"/> (a deleted server). The folder must still be the one
    /// opened, have a server file (<see cref="WorkspaceRootGuard.Markers"/>), and its parent must still be the one it
    /// was in. It is first renamed to <paramref name="doomed"/> next to it, so a half-finished delete never looks like a
    /// server; links inside are removed, never followed. A leftover systemd service file for it goes too, when the
    /// account may use sudo without a password.
    /// </summary>
    /// <param name="root">The real absolute path from <see cref="Resolve"/>, not a top-level folder.</param>
    /// <param name="doomed">A new plain ".wanut-deleting-..." name.</param>
    /// <param name="unitName">The server's service name (<see cref="RunnerScript.UnitName"/>), or null.</param>
    public static string DeleteServerFolder(string root, string doomed, string? unitName)
    {
        var parent = root[..root.LastIndexOf('/')];
        var name = root[(root.LastIndexOf('/') + 1)..];
        var unit = unitName is null
            ? string.Empty
            : $"u=/etc/systemd/system/{RemoteShell.Quote(unitName)}; if [ -f \"$u\" ]; then sudo -n rm -f -- \"$u\" 2>/dev/null && sudo -n systemctl daemon-reload 2>/dev/null; fi; ";
        return Sh(
            $"{Enter(root)}; " +
            $"{{ [ -f server.properties ] || [ -f eula.txt ] || [ -d libraries ]; }} || exit {MissingExit}; " +
            $"cd .. && [ \"$(pwd -P)\" = {RemoteShell.Quote(parent)} ] || exit {MovedExit}; " +
            $"{{ [ -e {RemoteShell.Quote(doomed)} ] || [ -L {RemoteShell.Quote(doomed)} ]; }} && exit {ExistsExit}; " +
            $"mv -- {RemoteShell.Quote(name)} {RemoteShell.Quote(doomed)} || exit 1; " +
            unit +
            $"rm -rf -- {RemoteShell.Quote(doomed)} 2>/dev/null; exit 0");
    }

    /// <summary>Enters the folder and checks it is still the real path that was opened.</summary>
    private static string Enter(string root) =>
        $"cd {RemoteShell.Quote(root)} 2>/dev/null || exit {NoFolderExit}; [ \"$(pwd -P)\" = {RemoteShell.Quote(root)} ] || exit {MovedExit}";

    // The user's login shell may not be POSIX (fish, csh), so every command runs in sh.
    private static string Sh(string script) => "sh -c " + RemoteShell.Quote(script);
}
