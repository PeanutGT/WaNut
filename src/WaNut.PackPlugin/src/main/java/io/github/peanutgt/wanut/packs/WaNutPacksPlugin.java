package io.github.peanutgt.wanut.packs;

import java.lang.reflect.Method;
import java.util.Locale;
import org.bukkit.Bukkit;
import org.bukkit.command.Command;
import org.bukkit.command.CommandSender;
import org.bukkit.command.ConsoleCommandSender;
import org.bukkit.entity.Player;
import org.bukkit.event.EventHandler;
import org.bukkit.event.Listener;
import org.bukkit.event.player.PlayerJoinEvent;
import org.bukkit.plugin.java.JavaPlugin;

/**
 * Sends a new resource pack to everyone online, and to each player who joins later, until the server stops. WaNut
 * types the command into the server console after the pack changes; server.properties gets the same pack for the
 * next start, so nothing is saved here. Only the console may use the command: it points every player's game at a
 * download address.
 */
public final class WaNutPacksPlugin extends JavaPlugin implements Listener {
    /** Join ticks to wait, so the pack from server.properties (sent during login on older versions) goes first. */
    private static final long JOIN_DELAY_TICKS = 20L;

    /** The pack WaNut set during this run; null when nothing was set, so joins keep the server.properties pack. */
    private volatile LivePack live;

    @Override
    public void onEnable() {
        getServer().getPluginManager().registerEvents(this, this);
        getLogger().info("WaNut pack helper ready");
    }

    @Override
    public boolean onCommand(CommandSender sender, Command command, String label, String[] args) {
        if (!(sender instanceof ConsoleCommandSender)) {
            sender.sendMessage("Only the server console can use this command.");
            return true;
        }

        if (args.length == 4 && args[0].equalsIgnoreCase("set")) {
            LivePack pack = LivePack.parse(args[1], args[2], args[3]);
            if (pack == null) {
                getLogger().warning("WaNutPacks: refused, the address must be http(s) and the SHA-1 40 hex digits");
                return true;
            }

            live = pack;
            int sent = 0;
            for (Player player : Bukkit.getOnlinePlayers()) {
                send(player, pack);
                sent++;
            }

            getLogger().info("WaNutPacks: sent pack " + pack.sha1Hex + " to " + sent + " players");
            return true;
        }

        if (args.length == 1 && args[0].equalsIgnoreCase("clear")) {
            live = LivePack.NONE;
            int cleared = 0;
            for (Player player : Bukkit.getOnlinePlayers()) {
                if (removePacks(player)) {
                    cleared++;
                }
            }

            getLogger().info("WaNutPacks: cleared pack for " + cleared + " players");
            return true;
        }

        return false;
    }

    @EventHandler
    public void onJoin(PlayerJoinEvent event) {
        final Player player = event.getPlayer();
        final LivePack pack = live;
        if (pack == null) {
            return;
        }

        getServer().getScheduler().runTaskLater(this, () -> {
            if (!player.isOnline() || live != pack) {
                return;
            }

            if (pack == LivePack.NONE) {
                removePacks(player);
            } else {
                send(player, pack);
            }
        }, JOIN_DELAY_TICKS);
    }

    private static void send(Player player, LivePack pack) {
        // Looked up by name: which overload exists depends on the server version, and the plugin runs on all of them.
        try {
            // Spigot/Paper 1.18+: a required pack makes the game leave when declined; Paper 1.20.3+ replaces the old one.
            Method full = player.getClass().getMethod("setResourcePack", String.class, byte[].class, String.class, boolean.class);
            full.invoke(player, pack.url, pack.sha1, null, pack.required);
            return;
        } catch (ReflectiveOperationException | RuntimeException e) {
            // Not there: try the older ones below.
        }

        try {
            // Paper 1.17: the hash as hex.
            Method paper = player.getClass().getMethod("setResourcePack", String.class, String.class, boolean.class);
            paper.invoke(player, pack.url, pack.sha1Hex, pack.required);
            return;
        } catch (ReflectiveOperationException | RuntimeException e) {
            // Not there: 1.16.5.
        }

        // 1.16.5 has only (url, hash): never required there.
        player.setResourcePack(pack.url, pack.sha1);
    }

    /** Removes every server pack the player has (1.20.3+ only); older games keep it until they rejoin. */
    private static boolean removePacks(Player player) {
        try {
            Method remove = player.getClass().getMethod("removeResourcePacks");
            remove.invoke(player);
            return true;
        } catch (ReflectiveOperationException | RuntimeException e) {
            return false;
        }
    }

    /** A checked pack: an http(s) address with no spaces and a 20-byte SHA-1. */
    static final class LivePack {
        static final LivePack NONE = new LivePack("", new byte[0], "", false);

        final String url;
        final byte[] sha1;
        final String sha1Hex;
        final boolean required;

        private LivePack(String url, byte[] sha1, String sha1Hex, boolean required) {
            this.url = url;
            this.sha1 = sha1;
            this.sha1Hex = sha1Hex;
            this.required = required;
        }

        static LivePack parse(String url, String sha1Hex, String required) {
            String lower = url.toLowerCase(Locale.ROOT);
            if (url.length() > 2048 || !(lower.startsWith("http://") || lower.startsWith("https://"))) {
                return null;
            }

            for (int i = 0; i < url.length(); i++) {
                char c = url.charAt(i);
                if (c <= ' ' || c == 0x7f) {
                    return null;
                }
            }

            if (sha1Hex.length() != 40) {
                return null;
            }

            byte[] hash = new byte[20];
            for (int i = 0; i < 20; i++) {
                int high = Character.digit(sha1Hex.charAt(i * 2), 16);
                int low = Character.digit(sha1Hex.charAt(i * 2 + 1), 16);
                if (high < 0 || low < 0) {
                    return null;
                }

                hash[i] = (byte) ((high << 4) | low);
            }

            if (!required.equals("true") && !required.equals("false")) {
                return null;
            }

            return new LivePack(url, hash, sha1Hex.toLowerCase(Locale.ROOT), required.equals("true"));
        }
    }
}
