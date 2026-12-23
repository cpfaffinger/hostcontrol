// Classifies container log lines (as "docker logs --timestamps" and "docker compose logs --timestamps" print them)
// into error, warn, info, access and plain. Used by unit.js; exported for node tests as well.
(function (root) {
    "use strict";

    // "web-1  | 2026-12-04T20:17:44.291Z message" (compose) or "2026-12-04T20:17:44.291Z message" (docker logs)
    const PREFIX = /^(?:([\w.-]+)\s+\|\s)?(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|[+-]\d\d:\d\d))\s?(.*)$/;

    // Combined/common access log, optionally behind a vhost: 1.2.3.4 - - [04/Dec/2026:21:17:44 +0100] "GET / HTTP/1.1" 200 2073
    const ACCESS = /^(?:\S+\s+)?\S+ \S+ \S+ \[[^\]]+\] "(?:[A-Z]+ \S+(?: [^"]*)?|-|[^"]*)" (\d{3}) /;

    // Apache "[core:error]", nginx "[error] 1#1:", php-fpm "[04-Dec-2026 ...] WARNING:"
    const BRACKET_ERROR = /\[(?:[\w.-]+:)?(?:emerg|alert|crit|error|err)\]/i;
    const BRACKET_WARN = /\[(?:[\w.-]+:)?(?:warn|warning)\]/i;
    const BRACKET_INFO = /\[(?:[\w.-]+:)?(?:notice|info|debug|trace)\]/i;

    // PostgreSQL / MySQL / php-fpm / many others: "ERROR:", "WARNING:", "LOG:"
    const COLON_ERROR = /\b(?:ERROR|FATAL|PANIC|CRITICAL|EMERGENCY|ALERT):/;
    const COLON_WARN = /\b(?:WARNING|WARN):/;
    const COLON_INFO = /\b(?:LOG|INFO|NOTICE|DEBUG\d?|STATEMENT|DETAIL|HINT):/;

    // "script.sh: info: ...", "warning: ..." - a level word followed by a colon, any case, at the start or after a separator.
    const PREFIX_ERROR = /(?:^|[\s:\]])(?:error|err|fatal|critical|crit|panic|emerg):\s/i;
    const PREFIX_WARN = /(?:^|[\s:\]])(?:warn|warning):\s/i;
    const PREFIX_INFO = /(?:^|[\s:\]])(?:info|notice|debug|trace):\s/i;

    // Start-up chatter of the official images (nginx, postgres, mariadb, php): information, not "other".
    const STARTUP = /docker-entrypoint|entrypoint\.sh:|Configuration complete; ready for start up|database system is ready to accept connections|ready for connections/i;

    // Words that mark a line on their own (whole words, upper case or well-known phrases, so "0 errors" stays plain).
    const WORD_ERROR = /\b(?:ERROR|ERR|FATAL|PANIC|CRITICAL|CRIT|EXCEPTION)\b|PHP (?:Fatal|Parse) error|Uncaught |Traceback \(most recent call last\)|Unhandled exception|\bfail(?:ed|ure)\b|\b\w*Exception\b|\bSegmentation fault\b|\bOOM\b|out of memory/;
    const WORD_WARN = /\b(?:WARN|WARNING|DEPRECATED|DEPRECATION)\b|PHP (?:Warning|Deprecated|Notice)|\b\w*Deprecation(?:Warning)?\b|\bdeprecated\b|\btimed? ?out\b|\bretry(?:ing)?\b/i;
    const WORD_INFO = /\b(?:INFO|NOTICE|DEBUG|TRACE|VERBOSE)\b/;

    // ANSI escape sequences (colours, bold, cursor moves) as terminal loggers write them.
    const ANSI = /\x1b\[[0-9;?]*[A-Za-z]/g;

    // Lines that continue the one before (stack traces, wrapped messages).
    const CONTINUATION = /^(?:\s+\S|at\s|#\d+\s|Stack trace:|Caused by:|\.\.\. \d+ more|\}$|\]$)/;

    function levelOfWord(word) {
        const w = String(word).toLowerCase();
        if (/^(fatal|panic|crit|critical|emerg|emergency|alert|error|err|severe)$/.test(w)) return "error";
        if (/^(warn|warning)$/.test(w)) return "warn";
        if (/^(info|information|notice|debug|trace|verbose|dbug|inf)$/.test(w)) return "info";
        return null;
    }

    function fromJson(msg) {
        if (msg[0] !== "{") return null;
        let o;
        try { o = JSON.parse(msg); } catch { return null; }
        if (!o || typeof o !== "object") return null;
        const status = o.res?.statusCode ?? o.status ?? o.statusCode ?? o.response?.status;
        const isRequest = (o.req || o.res || o.request || /^(request completed|incoming request)$/i.test(o.msg ?? ""));
        const lv = o.level ?? o.lvl ?? o.severity ?? o["@l"] ?? o.Level ?? o.log?.level;
        let level = null;
        // pino / bunyan: 10 trace, 20 debug, 30 info, 40 warn, 50 error, 60 fatal
        if (typeof lv === "number") level = lv >= 50 ? "error" : lv >= 40 ? "warn" : "info";
        else if (lv != null) level = levelOfWord(lv);
        if (isRequest && level !== "error" && level !== "warn") {
            return { level: Number(status) >= 500 ? "error" : "access", status: Number(status) || null };
        }
        if (level) return { level, status: null };
        if (o.error || o.err || o.exception || o["@x"]) return { level: "error", status: null };
        return { level: "info", status: null };
    }

    // The level stands at the start of a line. A payload logged in one line (64 KB and more) is not searched for words
    // to its end, for every line and every 5 s while following.
    const MAX_SEARCH = 2000;

    /** Level of one message (without timestamp and container prefix). */
    function classify(msg) {
        const full = msg ?? "";
        const json = fromJson(full.trim());
        if (json) return json;
        const text = full.slice(0, MAX_SEARCH);

        // Bots probing for /.env, wp-login.php, ...: Apache and nginx log each refused or missing file as an error,
        // although the same request also has its 403/404 access line. Counting them as errors would bury real ones.
        if (/AH01630: client denied by server configuration|AH01797: client denied/.test(text)) return { level: "access", status: 403 };
        if (/script '[^']*' not found or unable to stat|AH00128: File does not exist|open\(\) "[^"]*" failed \(2: No such file or directory\)/.test(text))
            return { level: "access", status: 404 };

        const access = ACCESS.exec(full); // the status comes after the address, which may be long
        if (access) {
            const status = Number(access[1]);
            return { level: status >= 500 ? "error" : "access", status };
        }
        if (BRACKET_ERROR.test(text) || COLON_ERROR.test(text)) return { level: "error", status: null };
        if (BRACKET_WARN.test(text) || COLON_WARN.test(text)) return { level: "warn", status: null };
        if (BRACKET_INFO.test(text) || COLON_INFO.test(text)) return { level: "info", status: null };
        // "level=error" / "lvl=warn" (logfmt), "[ERROR]" handled above, "E1204 ..." (glog)
        const kv = /\b(?:level|lvl|severity)=["']?(\w+)/i.exec(text);
        if (kv && levelOfWord(kv[1])) return { level: levelOfWord(kv[1]), status: null };
        if (PREFIX_ERROR.test(text)) return { level: "error", status: null };
        if (PREFIX_WARN.test(text)) return { level: "warn", status: null };
        if (PREFIX_INFO.test(text)) return { level: "info", status: null };
        if (WORD_ERROR.test(text)) return { level: "error", status: null };
        if (WORD_WARN.test(text)) return { level: "warn", status: null };
        if (WORD_INFO.test(text) || STARTUP.test(text)) return { level: "info", status: null };
        return { level: "plain", status: null };
    }

    /**
     * Splits the log text into lines with container, time, message, level and (for access lines) HTTP status.
     * A line that continues a stack trace takes the level of the line before it (same container).
     */
    function parse(text) {
        const out = [];
        const lastByContainer = new Map();
        // Colour codes of the container's own logger ("\x1b[32minfo\x1b[39m:", Wiki.js, winston, ...) would hide the level.
        for (const raw of String(text ?? "").replace(/\r/g, "").replace(ANSI, "").split("\n")) {
            if (raw === "") continue;
            const m = PREFIX.exec(raw);
            const container = m?.[1] ?? null;
            const time = m?.[2] ?? null;
            const msg = m ? m[3] : raw;
            const prev = lastByContainer.get(container ?? "");
            let c;
            if (prev && prev.level !== "access" && prev.level !== "plain" && CONTINUATION.test(msg)) c = { level: prev.level, status: null };
            else c = classify(msg);
            const line = { container, time, msg, level: c.level, status: c.status };
            out.push(line);
            lastByContainer.set(container ?? "", line);
        }
        return out;
    }

    const LABELS = { error: "FEHLER", warn: "WARN", info: "INFO", access: "REQ", plain: "–" };

    /** Short tag in front of a line: the HTTP status for requests, otherwise the level. */
    function label(line) {
        return line.status ? String(line.status) : LABELS[line.level] ?? "–";
    }

    /**
     * The message split for display as [class, text] pairs: in a request line the method and path ("req")
     * and the status code ("st2" … "st5") get their own class, everything else stays unstyled (null).
     */
    function segments(msg, status) {
        if (status) {
            const s = String(status);
            const m = /"([A-Z]+) ([^\s"]+)(?:\s[^"]*)?" (\d{3}) /.exec(msg);
            if (m && m[3] === s) {
                const reqStart = m.index + 1;
                const reqEnd = reqStart + m[1].length + 1 + m[2].length;
                const st = m.index + m[0].length - 4;
                return [[null, msg.slice(0, reqStart)], ["req", msg.slice(reqStart, reqEnd)], [null, msg.slice(reqEnd, st)],
                    ["st" + s[0], s], [null, msg.slice(st + 3)]].filter(p => p[1]);
            }
            const at = msg.indexOf(`" ${s} `);
            if (at >= 0) return [[null, msg.slice(0, at + 2)], ["st" + s[0], s], [null, msg.slice(at + 2 + s.length)]].filter(p => p[1]);
        }
        return [[null, msg]];
    }

    /** "2026-12-04 21:17:44" in the browser's time zone. */
    function formatTime(iso) {
        const d = new Date(iso);
        if (Number.isNaN(d.getTime())) return iso;
        const p = (n) => String(n).padStart(2, "0");
        return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}`;
    }

    /** A stable, readable hue per container name. */
    function hueOf(name) {
        let h = 0;
        for (const ch of String(name)) h = (h * 31 + ch.charCodeAt(0)) >>> 0;
        return (h % 12) * 30 + 15;
    }

    const api = { classify, parse, label, segments, formatTime, hueOf };
    if (typeof module === "object" && module.exports) module.exports = api;
    else root.HostControlLog = api;
})(typeof window !== "undefined" ? window : globalThis);
