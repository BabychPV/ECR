# run-api.sh user ops out seconds
: "${ECR_MEAS_PASSWORD:?the default BootstrapPassword of tools/setup-dev-db.ps1}"; export ECR_MEAS_PASSWORD MSYS_NO_PATHCONV=1; cd D:/ecr-measure
timeout "$4" powershell -NoProfile -ExecutionPolicy Bypass -File measure-api.ps1 -OldUrl http://localhost:5311 -NewUrl http://localhost:5312 -User "meas_$1" -Ops "D:/ecr-measure/$2.json" -Rounds 2 -Out "D:/ecr-measure/api-$3.csv" 2>&1 | cut -c1-330
