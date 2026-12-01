# Try floating and node-locked seats

From the repository root, run either example in Bash (including Ubuntu on Windows). The script uses curl and Python 3. It prompts for the product ID and key shown on the local **Licenses** page.

```bash
bash test-requests/seats.sh floating
bash test-requests/seats.sh node-locked
```

- **Floating** gives Alex a 15-minute lease. Run it again to renew the same lease.
- **Node-locked** prompts for the local administrator password, assigns Sam a seat, then activates it as a client. Enable **Allow Local Node-Locked Activations** and leave the reassignment cooldown blank or set it to `0` to reuse the seat immediately after removal.

Refresh **Licenses** at `http://localhost:8080/licenses` and expand the license to see the names. The two demos can run together on a license with one available seat in each mode.

```bash
bash test-requests/seats.sh floating release
bash test-requests/seats.sh node-locked release
```

For repeated runs, set `PRODUCT_ID` and `LICENSE_KEY` in your shell. Set `LICENSE_SERVER_URL` if your server is on a different port or host.
