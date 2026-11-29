# Security Policy

## Supported versions

Security fixes are applied to the latest code on the default branch. Older commits and unofficial builds are not guaranteed to receive security updates.

## Reporting a vulnerability

Please do not report security vulnerabilities in public issues or pull requests.

Use GitHub's **Report a vulnerability** option on this repository's **Security** tab to submit a private report. Include:
- A clear description of the vulnerability and its potential impact.
- The affected version, commit, file, or component.
- Reproduction steps or a proof of concept, if safe to provide.
- Any suggested mitigation.

If private vulnerability reporting is unavailable, contact the maintainer privately through the GitHub profile: https://github.com/DenysSepta

Please allow reasonable time for investigation and a fix before public disclosure.

## Security considerations

- The Windows listener accepts UDP trigger messages on the local network. Do not expose its ports to the public internet or configure router port forwarding for them.
- Keep firewall rules limited to trusted local networks.
- Review logs before sharing them; they may contain device names, local IP addresses, or other identifying network details.
- Do not publish credentials, private keys, access tokens, or unredacted diagnostic data in issues.
