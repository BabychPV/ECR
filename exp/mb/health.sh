# live readiness between runs: pause while it answers slower than 2 s
for i in $(seq 40); do t=$(curl -s -o /dev/null -m 10 -w '%{time_total} %{http_code}' http://localhost:5094/health/ready); echo "$(date +%T) live $t"; awk -v t="$t" 'BEGIN{split(t,a," "); exit !(a[1]<=2 && a[2]==200)}' && exit 0; sleep 15; done; exit 1
