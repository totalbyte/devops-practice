# ЛР 7 — команди для демонстрації (Observability: метрики, логи, дашборди, відкат за метриками)

Усі команди для **PowerShell**. Продовження ЛР 5–6: Argo CD бере все з [github.com/totalbyte/relativa-gitops](https://github.com/totalbyte/relativa-gitops), застосунок у namespace `antoniuk`, gateway — canary `Rollout`.

Як це влаштовано і чому — [docs/ai-guides/GITOPS.md](../ai-guides/GITOPS.md) → «Observability», шаблони чарту — [docs/ai-guides/HELM.md](../ai-guides/HELM.md), `/metrics`, логи і `FAIL_RATE` gateway — [docs/ai-guides/MICROSERVICES.md](../ai-guides/MICROSERVICES.md). Позначка 📸 — місце для скріншота.

## 0. Підготовка

У кожному новому вікні:

```powershell
Set-Alias kubectl "$env:LOCALAPPDATA\Microsoft\WinGet\Packages\Kubernetes.kubectl_Microsoft.Winget.Source_8wekyb3d8bbwe\kubectl.exe"
```

Порти: **8443** — Argo CD, **8080** — gateway, **3000** — client, **3001** — Grafana, **9090** — Prometheus, **3100** — дашборд Rollouts.

### 0a. Кластер на 8 ГБ

Стек моніторингу важкий: з 6 ГБ контейнер minikube упирається в ліміт пам'яті, і API-сервер перестає відповідати (`TLS handshake timeout`). Docker Desktop (WSL 2) за замовчуванням бачить половину RAM хоста — 8 ГБ, тому спершу більше пам'яті для WSL:

```powershell
Set-Content -Path "$env:USERPROFILE\.wslconfig" -Value "[wsl2]`nmemory=10GB" -Encoding ascii
```

Docker Desktop → Quit, потім `wsl --shutdown`, знову запустити Docker Desktop і перевірити (`~10430873600`):

```powershell
docker info --format "{{.MemTotal}}"
```

Перестворення кластера. Усе повертається з Git, вручну — лише Argo CD і два Secret-и:

```powershell
minikube delete
docker volume ls -q -f name=^minikube$
```

Якщо друга команда вивела `minikube`, том лишився від старого кластера і зламає новий — `docker volume rm minikube`.

```powershell
minikube start --driver=docker --cpus=4 --memory=8192
kubectl create namespace argocd
kubectl apply -n argocd --server-side --force-conflicts -f https://raw.githubusercontent.com/argoproj/argo-cd/v3.5.6/manifests/install.yaml
kubectl -n argocd get pods -w
```

```powershell
kubectl create namespace antoniuk
function New-Pass { -join ((48..57) + (65..90) + (97..122) | Get-Random -Count 40 | ForEach-Object { [char]$_ }) }
kubectl -n antoniuk create secret generic relativa-secrets "--from-literal=DB_PASS=$(New-Pass)" "--from-literal=RABBITMQ_PASS=$(New-Pass)" "--from-literal=JWT_SECRET=$(New-Pass)"
kubectl create namespace monitoring
kubectl -n monitoring create secret generic grafana-admin --from-literal=admin-user=admin --from-literal=admin-password=<пароль>
cd "D:\1Uni\4 course\1 semester\devops\relativa-gitops"
kubectl apply -f bootstrap/root.yaml
```

`<пароль>` — без кутових дужок: у PowerShell `<` зарезервований, і команда падає.

Окреме вікно, потім вхід (пароль новий, бо Argo CD встановлено заново):

```powershell
kubectl -n argocd port-forward svc/argocd-server 8443:443
```

```powershell
argocd admin initial-password -n argocd
argocd login localhost:8443 --username admin --insecure
```

Через 5–10 хв (образи тягнуться заново) — `argocd app list`: шість Application `Synced` / `Healthy`. Навантаження — `docker stats --no-stream`: ~6,6 з 8 GiB.

## 1. Стек моніторингу через Argo CD

Версії чартів:

```powershell
helm repo add prometheus-community https://prometheus-community.github.io/helm-charts
helm repo add grafana-community https://grafana-community.github.io/helm-charts
helm repo add grafana https://grafana.github.io/helm-charts
helm repo update
helm search repo prometheus-community/kube-prometheus-stack
helm search repo grafana-community/loki
helm search repo grafana/alloy
```

`94.4.0`, `21.6.4`, `1.16.0` — у `targetRevision` файлів `argocd-apps/kps.yaml`, `loki.yaml`, `alloy.yaml`. Окремим комітом, до `ServiceMonitor` у чарті:

```powershell
cd "D:\1Uni\4 course\1 semester\devops\relativa-gitops"
git add argocd-apps; git commit -m "Add monitoring stack"; git push
argocd app get root --refresh
argocd app list
kubectl -n monitoring get pods
```

`kps`, `loki`, `alloy` — `Synced` / `Healthy` (перший раз 3–7 хв); поди `alertmanager-kps-alertmanager-0`, `prometheus-kps-prometheus-0`, `kps-grafana-*` (3/3), `kps-operator-*`, `kps-kube-state-metrics-*`, `kps-prometheus-node-exporter-*`, `loki-0`, `loki-gateway-*`, `alloy-*` — `Running`. 📸 `argocd app list` і поди, UI: `root` → три нові Application.

Grafana (окреме вікно):

```powershell
kubectl -n monitoring port-forward svc/kps-grafana 3001:80
```

http://localhost:3001, `admin` / пароль із `grafana-admin`. 📸 Connections → Data sources: `Prometheus` і `Loki`.

## 2. Метрики застосунку

### 2a. `/metrics` у gateway

.NET-варіант з інструкції: `prometheus-net.AspNetCore`, `app.UseHttpMetrics()` + `app.MapMetrics()` у `Gateway/src/Relativa.Gateway/Program.cs`. Метрики — `http_requests_received_total` (лічильник) і `http_request_duration_seconds` (гістограма), мітки `method`, `code` (статус), `endpoint` (шаблон маршруту: `/version`, `/core/{**remainder}` — не сирий шлях, тому кардинальність мала). `/health` і `/metrics` не рахуються.

Образ `1.5.0` збирає CI з тегу після злиття PR:

```powershell
cd "D:\1Uni\4 course\1 semester\devops\devops-practice"
git checkout main; git pull
git tag v1.5.0; git push origin v1.5.0
gh run list --limit 3
```

### 2b. `ServiceMonitor` у чарті

Чарт 0.4.0: `templates/gateway-servicemonitor.yaml` (умова `metrics.enabled`, порт `http` Service-а gateway, `/metrics`, 15 s). Копія чарту в `relativa-gitops` і в `charts/relativa/values-minikube.yaml`:

```yaml
metrics:
  enabled: true

gateway:
  image:
    tag: "1.5.0"
```

Перевірка до коміту:

```powershell
cd "D:\1Uni\4 course\1 semester\devops\relativa-gitops"
git diff --no-index --stat=200 --ignore-cr-at-eol ..\devops-practice\helm\relativa charts\relativa 2>$null
helm template relativa charts/relativa -n antoniuk -f charts/relativa/values-minikube.yaml --skip-tests --show-only templates/gateway-servicemonitor.yaml
```

Перша команда — лише `values-minikube.yaml`.

```powershell
kubectl argo rollouts get rollout relativa-gateway -n antoniuk --watch
```

```powershell
git add charts; git commit -m "Release gateway 1.5.0 with metrics"; git push
argocd app get relativa --refresh
```

Rollout зупиняється на `pause: {}` (крок 1, один под `1.5.0`) — далі вручну, як у ЛР 6:

```powershell
kubectl argo rollouts promote relativa-gateway -n antoniuk
```

Після `Healthy` — трафік на gateway (окреме вікно, зупинка `Ctrl+C`):

```powershell
kubectl -n antoniuk run curl --rm -it --restart=Never --image=curlimages/curl -- sh -c 'while true; do curl -s -o /dev/null http://relativa-gateway:8080/version; sleep 0.2; done'
```

Сам ендпоінт:

```powershell
kubectl -n antoniuk run metrics --rm -i --restart=Never --image=curlimages/curl -- curl -s http://relativa-gateway:8080/metrics | Select-String '^http_request'
```

Prometheus (окреме вікно):

```powershell
kubectl -n monitoring port-forward svc/kps-prometheus 9090:9090
```

http://localhost:9090 → Status → Targets: `serviceMonitor/antoniuk/relativa-gateway/0`, 5/5 `UP`. 📸 Targets. Graph:

```promql
sum by (code) (rate(http_requests_received_total{namespace="antoniuk"}[1m]))
```

📸 запит і графік.

## Типові проблеми

- **API-сервер не відповідає, `TLS handshake timeout`, port-forward-и падають.** Бракує пам'яті minikube — `docker stats --no-stream` показує ліміт; розділ 0a.
- **`minikube start`: `bootstrap-kubelet.conf: no such file`.** Новий кластер підхопив старий Docker-том `minikube` — `minikube delete`, `docker volume rm minikube`, знову `start`.
- **`loki`: `additional properties 'minio' not allowed`.** Чарт 21.x не має ключа `minio` — прибрати його з values.
- **`no matches for kind "ServiceMonitor"`.** Чарт із `metrics.enabled` прийшов раніше за CRD `kps` — дочекатися `kps` `Healthy`; `retry` дотягне сам.
- **Ціль не з'являється в Targets.** Порт Service-а без імені `http`, або мітки Service не збігаються із селектором `ServiceMonitor`; `kubectl -n antoniuk get servicemonitor,svc -l app.kubernetes.io/component=gateway --show-labels`.
- **Запит у Graph порожній.** Немає трафіку або Rollout ще на старому образі без `/metrics` (`ImagePullBackOff` — CI для тегу ще не закінчився).
