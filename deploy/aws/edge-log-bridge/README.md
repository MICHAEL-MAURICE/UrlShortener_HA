# Edge log bridge (Lambda)

CloudFront real-time logs → Kinesis Data Streams → this function → MSK `click-events`.

Build the deployment package before `terraform apply`:

```bash
cd deploy/aws/edge-log-bridge && rm -rf build && pip install -r requirements.txt -t build && cp handler.py build/
```

Local check of the mapping logic (no AWS needed): `python3 test_handler.py`.
