<a name="try-floating-and-node-locked-seats"></a>

# Test floating and node-locked licenses

From the repository root, run either example in Bash (including Ubuntu on Windows). The script uses curl and Python 3. It prompts for the product ID and key shown on the local **Licenses** page.

The examples request RSA responses by default. For **ML-DSA only**, run `export LICENSE_FORMAT=MLDsaV1` in the same terminal first. The script checks whether the request succeeded. Use the [SDK example](../docs/offline.md#floating-licenses-offline) to verify the response in your application.

```bash
bash test-requests/seats.sh floating
bash test-requests/seats.sh node-locked
```

- **Floating** gives Alex a 15-minute lease. Run it again to renew the same lease.
- **Node-locked** prompts for the local administrator password, assigns the license to Sam and sends an activation request for Sam's ID. Enable **Allow Local Node-Locked Activations**. To allow immediate reassignment after removal, leave **Reassignment delay (days)** blank or set it to `0`.

Refresh **Licenses** at `http://localhost:8080/licenses` and expand the license to see both names. You can run both examples on the same license if it allows one more floating user and one more assignment.

```bash
bash test-requests/seats.sh floating release
bash test-requests/seats.sh node-locked release
```

For repeated runs, set `PRODUCT_ID` and `LICENSE_KEY` in your shell. Set `LICENSE_SERVER_URL` if your server is on a different port or host.
