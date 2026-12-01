# Pair over Tailscale

Pair a client with a host on the same tailnet without copying IP addresses, ports or session tokens.

## What you need

- A Tailscale account, or your own Headscale server (experimental, untested).
- On the host, the Tailscale CLI and TCP port 54124 available.
- On a desktop client, the machine connected to Tailscale.
- On Android and in the browser, nothing else. These clients run their own embedded Tailscale node, so there is no
  Tailscale app or system VPN. The first connection opens a browser to sign in.
- A tailnet policy that allows bootstrap and the host's WebSocket RPC listener.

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
- In the browser, the page talks to your server from another site. Headscale does not allow that by itself, so the
  browser may fail to connect unless a proxy in front of Headscale allows the tereditor page's address.
- On a desktop client and on the host, tereditor uses the installed Tailscale. Sign it in to Headscale yourself, for
  example with `tailscale login --login-server https://headscale.example.com`. tereditor never signs it in or changes it.
- Keep Headscale's default address ranges (`100.64.0.0/10` and `fd7a:115c:a1e0::/48`). tereditor accepts only those.

## Manage

- Revoke a device in Settings › Tailscale on the host.
- Sometimes pairing opens its own listener on the host. Settings › Host shows its address, and Stop listening stops
  it. It opens again the next time an approved device pairs.
- A standalone host must bind its listener to its Tailscale address.
