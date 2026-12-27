# Pair over Tailscale

Pair a client with a host on the same tailnet without copying IP addresses, ports or session tokens.

## What you need

- A Tailscale account, or your own Headscale server (experimental, untested).
- On the host, the Tailscale CLI and TCP port 54124 available.
- On a desktop client, the machine connected to Tailscale.
- On Android and in the browser, nothing else. These clients run their own embedded Tailscale node, so there is no
  Tailscale app or system VPN. The first connection opens a browser to sign in.
- A tailnet policy that lets your devices reach the host.

## Pair

1. On the host, enable Tailscale in Settings › Plugins, then open Settings › Tailscale.
2. On the client, find the host.
   - Desktop. Choose Settings › Host › Connect to a Tailscale host (or launch with `--tailscale`) and click Find hosts.
   - Android. Choose Connect over Tailscale and enter the host's MagicDNS name shown on the host.
3. Compare the pairing code and approve the device on the host.

Later launches remember the pairing.

## Headscale (experimental, untested)

Headscale is a control server you host yourself. tereditor can use it in place of Tailscale's own server. Nobody has
tested this with a real Headscale server yet.

- Android and the browser run their own Tailscale node. On the Tailscale screen, choose Use a Headscale server
  (experimental, untested) and enter your server's address, like `https://headscale.example.com`. Only https
  addresses work. Leave it empty to use Tailscale's own server.
- Changing the server signs this device out and forgets its pairing. The device joins the new server as a new device,
  so pair it with the host again. In the browser, a change made after Tailscale started needs a page reload.
- tereditor opens only sign-in pages on that exact address. The page may show a command for your server's
  administrator, who then approves the device.
- In the browser, the page talks to your server from another site. Headscale does not allow that by itself, so you
  must allow the page's address on your server. See the next section.
- On a desktop client and on the host, tereditor uses the installed Tailscale. Sign it in to Headscale yourself, for
  example with `tailscale login --login-server https://headscale.example.com`. tereditor never signs it in or changes it.
- Keep Headscale's default address ranges (`100.64.0.0/10` and `fd7a:115c:a1e0::/48`). tereditor accepts only those.

### Let the browser page reach your Headscale server

The browser blocks the page from reading answers from your server unless the server names the page's origin. Headscale
has no setting for this, so add one response header in the reverse proxy in front of it. Desktop, Android and the host
need nothing.

An origin is the scheme, host and port of the page, with no path. Allow the one you use, and only that one:

- The published client at `https://commandertvis.github.io/tereditor/app/`: the origin is `https://commandertvis.github.io`.
- A copy you host yourself: its own origin, such as `https://tereditor.example.com`.
- A page that a standalone host serves: the origin in the browser's address bar, such as `http://localhost:54123`.
  Nobody tested this one.

Only one request needs the header: `GET /key`. Use the exact origin. Do not use `*`, and do not allow credentials.
Do not add the header to other paths. The browser opens the control connection (`/ts2021`) and the relay (`/derp`) as
WebSockets, which this rule does not cover, and Headscale already answers `/derp/probe` itself. A second header there
makes the browser reject the answer.

Example for Caddy, with Headscale listening on `127.0.0.1:8080`:

```
headscale.example.com {
    @tereditor_key {
        method GET
        path /key
        header Origin https://commandertvis.github.io
    }
    header /key Vary Origin
    header @tereditor_key Access-Control-Allow-Origin https://commandertvis.github.io
    reverse_proxy 127.0.0.1:8080
}
```

The browser sends no preflight request for `/key`, so no `OPTIONS` rule is needed.

Also check these:

- Serve Headscale on the standard HTTPS port 443. The browser node always opens its control connection on port 443,
  whatever port the address names, so a server on another port does not connect.
- Your proxy must pass WebSocket upgrades. Caddy does this by default.
- A server on a private or local address may make Chrome ask for Local network access first. Nobody tested this.

If the page cannot read your server's answer to `GET /key`, the browser screen says that it could not reach the server
and that the server may need to allow this page. It names the page's origin and links to this section. The browser
cannot tell a blocked page from a server that is down, so check both. The page tests this once while the device has no
sign-in page, and again every 15 seconds while it keeps failing. For the details, open the browser's developer console
and look for `blocked by CORS policy` on `/key`. Tailscale's own server shows no such message.

The Caddy example above works in a lab test with the browser's Tailscale node. The full page, a public certificate,
Tailscale's relays and other proxies such as nginx are not tested.

## Manage

- Revoke a device in Settings › Tailscale on the host. Its open connections end within a few seconds.
- A pairing works only from the paired device, over Tailscale. It does not work from another device, over the local
  network, or through `tailscale serve`.
- Sometimes pairing opens its own listener on the host. Settings › Host shows its address, and Stop listening stops
  it. It opens again the next time an approved device pairs.
- A standalone host must bind its listener to its Tailscale address.
