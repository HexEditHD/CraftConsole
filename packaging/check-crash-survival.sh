#!/usr/bin/env bash
# Kills the running panel service and checks that the server it launched survives, that the
# restarted panel takes commands for it again, and that a normal stop still behaves.
# Needs a JDK, curl and a panel with no password set yet.
set -euo pipefail

SYSTEMCTL=${SYSTEMCTL:-sudo systemctl}
UNIT=${UNIT:-craftconsole.service}
URL=${URL:-https://127.0.0.1:5178}
DIR=${DIR:-/srv/minecraft/crash-check}
AS=${AS-sudo -u craftconsole}   # runs a command as the panel's user

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

api() { curl -ksf -m 20 -b "$work/jar" -c "$work/jar" -H "Origin: $URL" -H 'Content-Type: application/json' -X "$1" "$URL$2" ${3:+-d "$3"}; }
fail() { echo "FAILED: $*" >&2; exit 1; }
wait_for() { local what=$1; shift; for _ in $(seq 60); do "$@" >/dev/null 2>&1 && return; sleep 0.5; done; fail "$what"; }
logged() { $AS grep -q -- "$1" "$DIR/logs/latest.log"; }
server_pid() { pgrep -f -- "-jar $DIR/server.jar"; }
sign_in() { api POST "/api/auth/$1" '{"username":"admin","password":"Crash-check-12345"}'; }
attached() { api GET /api/status | grep -q '"attached":true'; }

# The smallest thing the panel takes for a Minecraft server.
cat > "$work/Main.java" <<'JAVA'
import java.io.*; import java.nio.file.*; import java.time.LocalTime;
public class Main {
  static PrintStream file;
  static void log(String m) {
    String s = "[" + LocalTime.now().withNano(0) + "] [Server thread/INFO]: " + m;
    System.out.println(s); file.println(s);
  }
  public static void main(String[] a) throws Exception {
    Files.createDirectories(Path.of("logs"));
    file = new PrintStream(new FileOutputStream("logs/latest.log"), true);
    log("Done (1.0s)! For help, type \"help\"");
    var in = new BufferedReader(new InputStreamReader(System.in));
    for (String l; (l = in.readLine()) != null; ) { log("received " + l); if (l.equals("stop")) return; }
  }
}
JAVA
javac -d "$work/classes" "$work/Main.java"
jar cfe "$work/server.jar" Main -C "$work/classes" .
chmod -R a+rX "$work"
$AS mkdir -p "$DIR"
$AS cp "$work/server.jar" "$DIR/server.jar"
$AS touch "$DIR/server.properties"   # how the panel recognises a server's folder

wait_for "the panel is not answering" sign_in setup
id=$(api POST /api/profiles "{\"name\":\"crash check\",\"mode\":\"Managed\",\"javaPath\":\"java\",\"jarPath\":\"$DIR/server.jar\",\"workingDirectory\":\"$DIR\",\"minRamMb\":64,\"maxRamMb\":128}" | grep -o '"id":"[^"]*"' | head -1 | cut -d'"' -f4)
api POST "/api/servers/$id/start" >/dev/null
wait_for "the server did not start" logged "Done ("
pid=$(server_pid)

$SYSTEMCTL kill -s KILL --kill-whom=main "$UNIT"
sleep 2
[ "$(server_pid)" = "$pid" ] || fail "the server died with the panel"
wait_for "the panel did not come back" sign_in login
wait_for "the panel did not reconnect" attached
api POST "/api/servers/$id/command" '{"command":"hello again"}' >/dev/null
wait_for "the command did not arrive" logged "received hello again"
echo "ok: the server survived the crash and takes commands"

# Relaunched by the new panel, it is the panel's own again and stops with it.
api POST "/api/servers/$id/restart" >/dev/null
wait_for "the server did not restart" logged "Done ("
$SYSTEMCTL stop "$UNIT"
server_pid && fail "the server outlived a normal stop"
logged "received stop" || fail "the server was killed instead of stopped"
echo "ok: a normal stop shuts the server down cleanly"
$AS rm -r "$DIR"
