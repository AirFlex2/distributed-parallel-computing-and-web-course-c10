# Об'єднаний навчальний проєкт С10: «Запис на вибіркові дисципліни»
**Лабораторні роботи №1–4: Web + РПО** (`.NET 8`, `PostgreSQL 16`, `Nginx`, `Kafka 3.9 KRaft`, `Python Ray 2.38`, `Apache Spark 3.5.5`, `Docker Compose`, `JavaScript ES6+`)

---

## 1. Курс і тема

- **Дисципліни та реалізований обсяг**:
  - **«Обмін даними у Web-застосунках»**: ЛР1 (`О1.1–О1.7`, `Д1.1–Д1.5`), ЛР2 (`О2.1–О2.4`), ЛР3 (`О3.1–О3.4`), **ЛР4 (`О4.1–О4.5` — повний основний обсяг: `202` + `Location` + `GET /v1/operations/{id}` з `Retry-After`, Transactional Outbox + Kafka `domain-events`, `external-sim` + `decanate_roster` + `notifications`, стійкість до повторів / збоїв / `503`, клієнтське опитування та UI ЛР4)**.
  - **«Розподілені та паралельні обчислення» (РПО)**: ЛР1 (`О1.1–О1.5`, `Д1.1–Д1.4`), ЛР2 (`О2.1–О2.4`), ЛР3 (`О3.1–О3.4`), **ЛР4 (`О4.1–О4.5` — повний основний обсяг: генератор Parquet зі skew, пакетні звіти Spark з `explain("formatted")` і метриками стадій, еталонна перевірка без Spark, аналіз і усунення перекосу ключів через `salting`, відмовостійкість при зупинці `spark-worker-1`)**.
  - *Додаткові пункти **Д2.x**, **Д3.x**, **Д4.x** обох курсів (CloudEvents, AsyncAPI, наскрізний tracing у Kafka, DLQ, порівняння кількох методів skew / AQE / broadcast / atomic swap / чутливості параметрів), а також завдання **ЛР5–ЛР6** навмисно не реалізовувалися.*
  - *Порівняльний режим*: базова стан-мітка до впровадження ЛР4 зафіксована на коміті `92cb00b`; через `REGISTRATION_EXECUTION_MODE=dpc_queue` збережено зворотну сумісність із чергою РПО ЛР1–ЛР3 (за замовчуванням у ЛР4 — `kafka_outbox`), а `DPC_EXECUTION_BACKEND=local|ray` перемикає Ray-кластер і локальний виконавець РПО.
- **Тема**: **С10. Запис на вибіркові дисципліни** (резервування місць, контроль лімітів $K=5$ та $\le 30.0$ ЄКТС, формування відомості деканату `decanate_roster`).
- **Виконавець**: **Зінківський Тимур Євгенійович**, група **ІТІНФ-23-2** (індивідуальне виконання за погодженням викладача).

---

## 2. Архітектура та API

### 2.1 Загальна схема та взаємодія

```mermaid
flowchart LR
    Client["Web UI :3000<br>(JS ES6+)"] -->|CORS + Bearer| Nginx["Nginx :8080 / :8000<br>(least_conn & dpc_backend)"]
    Nginx -->|"/v1/auth, /v1/enrollments,<br>/v1/operations, /v1/disciplines, /v1/groups"| WebNodes["app-a :8001 & app-b :8002<br>(.NET 8 Minimal API)"]
    Nginx -->|"/v1/enrollment-requests,<br>/v1/compute, /v1/reports, /metrics"| AppA["app-a (Черга + Reports API)"]
    WebNodes --> Postgres[("PostgreSQL 16 :5432<br>outbox_events, operations,<br>notifications, spark_report_runs")]
    Postgres --> Publisher["outbox-publisher (.NET --publisher)"]
    Publisher -->|"Kafka domain-events<br>(3 партиції, key=student_id)"| Kafka["Apache Kafka 3.9 (KRaft)"]
    Kafka --> Worker["kafka-worker (.NET --worker)<br>+ processed_messages"]
    Worker -->|"POST /registrations + Idempotency-Key"| ExtSim["external-sim :8090<br>(FastAPI /registrations)"]
    Worker -->|"decanate_roster + notifications"| Postgres
    AppA -->|"DPC_EXECUTION_BACKEND=ray"| RayHead["ray-head 127.0.0.1:8266"]
    RayHead --> RayWorker["ray-worker (4 CPU)"]
    AppA -->|"POST /refresh, GET /reference"| SparkRunner["spark-runner :8095<br>(PySpark 3.5.5 + PyArrow)"]
    SparkRunner --> SparkMaster["spark-master (:7077 / :8088)"]
    SparkMaster --> SparkW["spark-worker-1 & spark-worker-2<br>(по 2 CPU / 2 GiB)"]
    SparkRunner --> ParquetData[("/data/datasets (control / main)")]
```

Web-контур (`app-a`, `app-b`) резервує місце (`held`) через `POST /v1/enrollments` і в тій самій транзакції записує подію `enrollment.created` (або `group.full`) у `outbox_events`. Виклик `POST /v1/enrollments/{id}/registrations` у режимі `REGISTRATION_EXECUTION_MODE=kafka_outbox` створює рядок `operations` (`pending`) і подію `registration.requested` в `outbox_events`, негайно повертаючи `202 Accepted` із заголовками `Location: /v1/operations/{op}` і `Retry-After`. Окремий `outbox-publisher` публікує події в Kafka-топік `domain-events`, а `kafka-worker` перевіряє дедуплікацію в `processed_messages`, звертається до зовнішнього сервісу `external-sim` (:8090) і фіксує `decanate_roster`, статус запису `confirmed`, результат `operations` та запис у `notifications`. Контур РПО ЛР4 надає API пакетного звіту `/v1/reports/main*`, який запускає завдання на кластері Spark 3.5.5 (`spark-master` + 2 воркери) поверх Parquet-наборів і звіряється з незалежним Python/PyArrow-еталоном.

### 2.2 HTTP API та контракт

Контракт OpenAPI 3.1 (з розширеннями `x-course` та форматом помилок RFC 9457 Problem Details) зафіксовано в [openapi.yaml](openapi.yaml).

| Контур | Метод і шлях | Короткий опис |
| :--- | :--- | :--- |
| **Auth / Web ЛР3** | `POST /v1/auth/login`, `POST /v1/auth/logout`, `GET /v1/me` | Вхід за `username`/`password`, спільна сесія в БД (`app-a`/`app-b`), негайне відкликання токена `wbt_...` |
| **Каталог Web C10** | `GET /v1/disciplines`, `GET /v1/students`, `GET /v1/students/{id}` | Каталог із Base64-курсором; картка та список студентів із фільтрацією власника/`staff` |
| **Записи Web C10** | `POST/GET /v1/enrollments`, `GET/PATCH /v1/enrollments/{id}` | Резервування (`held`, `Idempotency-Key`), читання (`404`-паритет), переведення групи (`If-Match`/`ETag`, блокування при активній операції / `decanate_roster` / простроченні) |
| **Асинхронні операції Web ЛР4** | `POST .../registrations`, `GET /v1/operations/{op}`, `.../confirm`, `.../cancel` | `202 Accepted` + `Location` + `Retry-After` (ідемпотентно між `app-a`/`app-b`), опитування стану операції (`pending`/`running`/`succeeded`/`failed`, `404` чужому користувачу), підтвердження або скасування |
| **Персонал (Staff)** | `POST /v1/groups/{id}/close` | Закриття групи персоналом деканату (`403` для ролі `user`) |
| **Черга РПО ЛР1–ЛР3** | `POST/GET /v1/enrollment-requests`, `GET /v1/group-seats`, `GET /v1/decanate-roster` | Черга РПО (`202`/`429`), опитування з `first_read_at`, інваріант місць, відомість деканату |
| **Звіти Spark (РПО ЛР4)** | `POST /v1/reports/main/refresh`, `GET /v1/reports/main`, `GET /v1/reports/main/reference` | Запуск перерахунку в Spark (`202`/`409` при активному запуску), отримання `plan`/`stages`/рядків звіту та незалежний еталонний розрахунок PyArrow |
| **Обчислення та службові** | `POST /v1/compute`, `GET /health`, `GET /metrics`, `/v1/internal/ray-effect-receiver`, `/v1/admin/reset` | Інтегрування в процесах ОС, стан вузлів, закон Літтла + `in_flight`, приймач Ray, тестове скидання |

---

## 3. Структура репозиторію та перевикористані компоненти каркасів

### 3.1 Каталоги й файли

| Каталог / файл | Призначення |
| :--- | :--- |
| `src/EnrollmentService/Endpoints/` | Minimal API: `AuthEndpoints`, `EnrollmentEndpoints`, `OperationEndpoints`, `GroupEndpoints`, `EnrollmentRequestEndpoints`, `InternalReceiverEndpoints`, `ComputeEndpoints`, `ReportEndpoints`, `DiagnosticsEndpoints`, `AdminEndpoints` |
| `src/EnrollmentService/Domain/` | Предметні правила С10 та інваріанти (`EnrollmentPolicy`, `EnrollmentDomainRules`, `Entities`, `ServiceResult`) |
| `src/EnrollmentService/Http/` | Middleware та HTTP-допоміжні модулі (`BearerAuthMiddleware`, `GracefulShutdownMiddleware`, `RequestIdentityMiddleware`, `ProblemDetailsMapper`, `HttpPayloadHelper`, `RequestIdentity`) |
| `src/EnrollmentService/Queues/` | Реалізації обмеженої черги (`IBoundedRequestQueue`, `MonitorRequestQueue`, `ChannelRequestQueue`) |
| `src/EnrollmentService/Services/` | `WebAuthService`, `EnrollmentService`, `RegistrationOperationService`, `OutboxPublisherService`, `KafkaRegistrationWorkerService`, `SparkReportService`, `EnrollmentWorkerPool`, `FaultInjector`, `RayTaskClient`, `RayEffectReceiverService`, `EnrollmentRequestProcessor`, `ParallelComputeService` |
| `src/EnrollmentService/Repositories/` | Доступ до PostgreSQL через `Npgsql 8.0` без ORM (`AuthRepository`, `EnrollmentRepository`, `OutboxRepository`, `OperationRepository`, `SparkReportRepository`, `EnrollmentRequestRepository`, `DecanateRepository`, `GroupRepository`) |
| `external-sim/` | `app.py`, `Dockerfile`, `requirements.txt` — симулятор зовнішньої системи деканату (`:8090`, `/registrations` з `Idempotency-Key`, `/effects`, `/admin/unavailable`, `/admin/reset`) |
| `spark/` і `tools/` | `spark/runner.py`, `spark/jobs/report.py`, `spark/reference_calc.py`, `tools/generate_parquet.py`, `tools/spark_stages.py` — генератор Parquet, пакетний Spark-звіт, еталон без Spark і розбір event-логів |
| `ray_worker/` | `app.py`, `Dockerfile`, `requirements.txt` — кластер Ray 2.38 + FastAPI диспетчер (`/health`, захищений `/dispatch`), `@ray.remote` із ретраями та збоєм `after_effect_before_ack` |
| `migrations/` і `configs/` | SQL-міграції `001`–`014` з контролем SHA-256 (`014` — `operations`, `outbox_events`, `processed_messages`, `notifications`, `spark_report_runs`); `configs/kafka/topics.sh`, `configs/spark/spark-defaults.conf` |
| `client/` | Браузерний клієнт ES6+ без фреймворків (`index.html`, `api.js`, `serve.mjs`, `start_client.ps1`, `start_client.sh`) |
| `tests/EnrollmentService.Tests/` | Набір тестів xUnit (`WebLab4AsyncOutboxTests.cs`, `DpcLab4SparkReportTests.cs`, `WebLab3AuthAndAccessTests.cs`, `DpcLab3RayAndRecoveryTests.cs` та тести ЛР1–ЛР2) |
| `scripts/`, `docs/` та конфіги | `openapi.yaml`, `.spectral.yaml`, `checks.yaml`, `compose.yaml`, `nginx.conf`, `scripts/verify_all.ps1|.sh`, `scripts/measure_compute.ps1`, `scripts/measure_metrics_500.ps1`, [docs/architecture-and-experiments.md](docs/architecture-and-experiments.md) |

### 3.2 Перевикористання та адаптація викладацьких каркасів

- **`checks.yaml` на базі `joint/checks-template.yaml` і курсових `checks.example.yaml`**: об'єднано секції перевірок `web` (`О1.5`, `О1.6`, `Д1.4`, `О2.3`, `О2.4`, `О3.3`, `О3.4`, `О4.4`, `О4.5`), `dpc` (`О1.5`, `Д1.4`, `О2.2`, `О3.2`, `О4.1`, `О4.4`, `О4.5`) та наскрізний `scenario` (`/v1/enrollments/{enrollment}/registrations` -> опитування `/v1/operations/{operation}` -> `/v1/enrollments/{enrollment}` `confirmed`).
- **Сервіси й утиліти Web ЛР4 з `a-kovt/web-interactions-course`**: адаптовано `external-sim/app.py` (маршрут `POST /registrations` із детермінованими затримкою 1–5 с, `10%` відмов за академічною заборгованістю та `5%` тимчасових `503`), а також `configs/kafka/topics.sh` (`domain-events` із 3 партиціями) без перенесення нерелевантних шаблонів CloudEvents/DLQ (`Д4.x`).
- **Конфігурація Spark та розбір стадій з `a-kovt/distributed-parallel-computing-course`**: адаптовано `configs/spark/spark-defaults.conf` та `tools/spark_stages.py` (розбір `SparkListenerStageCompleted`, min/median/max тривалості й записів, shuffle read/write та `ExecutorLostFailure`).
- **Контракт OpenAPI 3.1 та правила лінтингу (`.spectral.yaml`, `openapi.yaml`)**: розширено маршрутами `/v1/operations/{op}` та `/v1/reports/main*` із перевіркою `spectral:oas`.

---

## 4. Вимоги, збірка, запуск та порівняльні режими

### 4.1 Мінімальні версії інструментів, ресурси та порти

| Компонент / ресурс | Мінімальна вимога | Перевірено на стенді |
| :--- | :--- | :--- |
| **Docker Engine** | `>= 24.0` | `29.9.3` |
| **Docker Compose (v2)** | `>= 2.20` | `v5.7.1` |
| **.NET SDK** | `>= 8.0` | `9.0.319` (цільова платформа проєкту `net8.0`) |
| **Node.js** | `>= 20.0` (з `npx` для Spectral і `client/serve.mjs`) | `v26.13.0` |
| **PowerShell (`pwsh`)** | `>= 7.4` (для `verify_all.ps1` / `measure_compute.ps1`) | `7.6.10` |
| **Процесор і ОЗУ** | Від `4` логічних ядер та `6 ГБ` вільної ОЗУ (`8+ ГБ` рекомендовано для Spark + Kafka + Ray + .NET) | `AMD Ryzen 7 5700X3D` (`8` ядер / `16` потоків), Docker WSL2 `16 CPU / 15.58 GiB RAM` |
| **Вільні порти хоста** | `3000` (Web UI), `5432` (PostgreSQL), `8000`/`8080` (Nginx), `8001` (`app-a`), `8002` (`app-b`), `127.0.0.1:8090` (`external-sim`), `127.0.0.1:8095` (`spark-runner`), `127.0.0.1:8280` (`spark-master` UI), `127.0.0.1:4040` (Spark App UI), `127.0.0.1:8266` (`ray-head`) | Усі вільні на `localhost` (Kafka `:9092` — у внутрішній мережі Compose) |

### 4.2 Базовий запуск і ключові змінні середовища

SQL-міграції (`001`–`014`) та початкові тестові дані застосовуються автоматично при старті (`DatabaseInitializer`). Шаблон змінних наведено в [.env.example](.env.example).

1. **Запуск контейнерного стенду** (`postgres`, `kafka`, `external-sim`, `outbox-publisher`, `kafka-worker`, `ray-head`, `ray-worker`, `spark-master`, `spark-worker-1`, `spark-worker-2`, `spark-runner`, `app-a`, `app-b`, `nginx`):
   ```powershell
   docker compose up -d --build
   ```
2. **Генерація Parquet-наборів для Spark (РПО О4.1)**:
   ```powershell
   docker compose exec spark-runner python /app/tools/generate_parquet.py --preset control --out /data/datasets/control
   docker compose exec spark-runner python /app/tools/generate_parquet.py --preset main --rows 2000000 --hot-share 0.4 --seed 42 --parts 16 --out /data/datasets/main
   ```
3. **Запуск браузерного клієнта (`http://localhost:3000`)**:
   ```powershell
   pwsh client/start_client.ps1
   ```
   *(Під час `scripts/verify_all.ps1` клієнт `client/serve.mjs` піднімається та зупиняється автоматично).*

| Змінна | За замовчуванням | Призначення |
| :--- | :--- | :--- |
| `REGISTRATION_EXECUTION_MODE` | `kafka_outbox` | Канал виконання `/registrations`: `kafka_outbox` (Web ЛР4) або `dpc_queue` (сумісність із ЛР1–ЛР3) |
| `KAFKA_BOOTSTRAP_SERVERS` / `KAFKA_DOMAIN_EVENTS_TOPIC` | `kafka:9092` / `domain-events` | Адреса брокера Kafka та топік доменних подій (3 партиції) |
| `EXTERNAL_SIM_URL` / `OPERATION_RETRY_AFTER_SECONDS` | `http://external-sim:8090` / `2` | Зовнішній симулятор деканату та рекомендований інтервал `Retry-After` для клієнта |
| `SPARK_RUNNER_URL` / `SPARK_DEFAULT_DATASET` / `SPARK_SALT_BUCKETS` | `http://spark-runner:8095` / `main` / `8` | Адреса сервісу запуску Spark 3.5.5, набір за замовчуванням і кількість бакетів для `salting` |
| `DPC_EXECUTION_BACKEND` | `ray` | Бекенд виконання задач РПО ЛР3: `ray` (через Ray-кластер) або `local` (локальний виконавець без Ray) |
| `RAY_DISPATCHER_URL` / `RAY_TASK_MAX_RETRIES` | `http://ray-head:8266` / `3` | Адреса диспетчера Ray і кількість повторів |
| `API_AUTH_TOKEN` / `INTERNAL_RECEIVER_SECRET` | Службові секрети | Bearer для РПО/внутрішніх маршрутів і `X-Ray-Internal-Secret` |
| `AUTH_TOKEN_TTL_MINUTES` / `CORS_ALLOWED_ORIGINS` | `120` / `http://localhost:3000,http://127.0.0.1:3000` | TTL Web-токенів `wbt_...` і явний список Origin (без `*`) |
| `QUEUE_CAPACITY` / `WORKERS` / `IN_FLIGHT_LIMIT` | `100` / `3` / `3` | Місткість черги, кількість воркерів і ліміт активних задач |
| `EXECUTION_MODEL` / `QUEUE_ENGINE` | `async_tasks` / `custom_monitor` | Режим воркерів і реалізація черги |
| `ALLOW_TEST_OVERRIDES` / `FAULTS` / `UNSAFE_MODE` | `false` / `off` / `false` | Режим стендового скидання, ін'єкції збоїв та небезпечного режиму ЛР1 |

Демо-акаунти Web-контуру: `student-1`..`student-3` та `student-web-o21-001`..`500` (роль `user`, пароль `StudentPass2026!`), `staff-1` / `deanery` (роль `staff`, пароль `StaffPass2026!`).

### 4.3 Команди запуску всіх порівняльних режимів

```powershell
# 1. Канал підтвердження запису (ЛР4 kafka_outbox vs ЛР1-ЛР3 dpc_queue)
$env:REGISTRATION_EXECUTION_MODE = "dpc_queue"; docker compose up -d --force-recreate app-a app-b; docker compose restart nginx
# Повернення до ЛР4 kafka_outbox:
Remove-Item Env:REGISTRATION_EXECUTION_MODE -ErrorAction SilentlyContinue; docker compose up -d --force-recreate app-a app-b; docker compose restart nginx

# 2. Режим виконання РПО ЛР3: Ray-кластер (за замовчуванням) vs локальний виконавець без Ray
$env:DPC_EXECUTION_BACKEND = "local"; docker compose up -d --force-recreate app-a app-b; docker compose restart nginx
# Повернення до Ray:
Remove-Item Env:DPC_EXECUTION_BACKEND -ErrorAction SilentlyContinue; docker compose up -d --force-recreate app-a app-b; docker compose restart nginx

# 3. Пакетний звіт Spark (РПО ЛР4 О4.2–О4.4): baseline vs salting + звірка з reference
$h = @{ Authorization = "Bearer secret-c10-token-2026"; "Content-Type" = "application/json" }
Invoke-RestMethod -Uri "http://localhost:8000/v1/reports/main/refresh" -Method Post -Headers $h -Body '{"dataset":"main","mode":"baseline","partitions":16,"salt_buckets":8}'
Invoke-RestMethod -Uri "http://localhost:8000/v1/reports/main/refresh" -Method Post -Headers $h -Body '{"dataset":"main","mode":"salting","partitions":16,"salt_buckets":8}'
Invoke-RestMethod -Uri "http://localhost:8000/v1/reports/main" -Method Get -Headers $h
Invoke-RestMethod -Uri "http://localhost:8000/v1/reports/main/reference?dataset=main" -Method Get -Headers $h

# 4. Модель виконання воркерів (РПО Д1.1) та обмежена черга (Д1.3): async_tasks vs dedicated_threads / custom_monitor vs system_channel
$env:EXECUTION_MODEL = "dedicated_threads"; $env:QUEUE_ENGINE = "system_channel"; docker compose up -d --force-recreate app-a; docker compose restart nginx

# 5. Повернення у штатний захищений режим
Remove-Item Env:EXECUTION_MODEL, Env:QUEUE_ENGINE, Env:UNSAFE_MODE, Env:ALLOW_TEST_OVERRIDES, Env:FAULTS -ErrorAction SilentlyContinue
docker compose up -d --force-recreate app-a app-b; docker compose restart nginx
```

---

## 5. Лабораторні (відповідність вимогам ЛР1–ЛР4)

### 5.1 Курс «Обмін даними у Web-застосунках»

| Пункт | Реалізація (файл) | Перевірка та результат |
| :--- | :--- | :--- |
| **Web О1.1** | `Services/EnrollmentService.cs`, `Domain/EnrollmentDomainRules.cs` | E2E: ЖЦ `held -> confirmed/cancelled/expired`, вікно `[opens_at, closes_at)`, ліміти `K=5`, `30.0` ЄКТС |
| **Web О1.2** | `migrations/001`–`014`, `Services/DatabaseInitializer.cs` | Старт БД із SHA-256 контролем міграцій, композитні FK без дублювання |
| **Web О1.3** | `openapi.yaml`, `Http/ProblemDetailsMapper.cs` | Spectral lint: `0` помилок і `0` попереджень; помилки у форматі RFC 9457 |
| **Web О1.4** | `Endpoints/EnrollmentEndpoints.cs`, `Endpoints/GroupEndpoints.cs` | `POST` повертає `201 Created`, `Location`, `X-Request-ID`; `400`/`404`/`409`/`422` |
| **Web О1.5** | `Repositories/EnrollmentRepository.cs`, `Repositories/GroupRepository.cs` | Base64 `next_cursor` без пропусків/дублів; некоректний курсор -> `400` |
| **Web О1.6** | `nginx.conf`, `compose.yaml`, `Extensions/ServiceCollectionExtensions.cs` | `least_conn` між `app-a`/`app-b`, CORS `OPTIONS` з `X-Request-ID` |
| **Web О1.7** | `client/index.html`, `client/api.js` | Браузерний клієнт JS ES6+ безпечно ігнорує зайві поля сервера |
| **Web Д1.1** | `Domain/EnrollmentDomainRules.cs`, `tests/EnrollmentService.Tests/` | Чиста функція `EnrollmentDomainRules.IsWithinEnrollmentWindow` перевірена unit-тестами xUnit |
| **Web Д1.2** | `client/api.js`, `client/serve.mjs` | Окремий клієнтський стек на JavaScript (`:3000`) без фреймворків |
| **Web Д1.3** | `tests/EnrollmentService.Tests/BusinessErrorStatusTests.cs`, `Http/ProblemDetailsMapper.cs` | Правило RFC 9457 перетворено на автоматичний тест: помилки повертають `application/problem+json` з полями `type`, `title`, `status`, `detail` |
| **Web Д1.4** | `Http/RequestIdentityMiddleware.cs`, `Services/StructuredJsonLogger.cs` | W3C `traceparent` -> `X-Trace-Id`, структуровані JSON-логи |
| **Web Д1.5** | `Domain/EnrollmentDomainRules.cs`, `Services/EnrollmentService.cs` | Перевірка розкладу в `Europe/Kyiv`, зберігання міток у UTC |
| **Web О2.1** | `Repositories/EnrollmentRepository.cs`, `migrations/013_web_o21_500_students.sql`, `compose.yaml` | 500 конкурентних запитів на `app-a`/`app-b` за `0.762 с`: `25×201`, `475×409`, `available=0`, `taken=25/25`, `invariant_holds=true` |
| **Web О2.2** | `migrations/011_*.sql`, `Repositories/EnrollmentRepository.cs` | SHA-256 відбиток тіла; повтор на `app-b` повертає `201`, зміна тіла -> `422` |
| **Web О2.3** | `Services/FaultInjector.cs`, `Endpoints/EnrollmentEndpoints.cs` | Збій `after_commit_before_response` -> `fault.hit`, повтор через `app-b` без дубля |
| **Web О2.4** | `client/api.js` | `AbortController` таймаут, backoff + jitter, дотримання `Retry-After` |
| **Web О3.1** | `Services/WebAuthService.cs`, `Repositories/AuthRepository.cs`, `Http/RequestIdentityMiddleware.cs` | `PBKDF2-SHA256`, непрозорі токени `wbt_...`, спільна сесія та миттєвий `logout` на `app-a`/`app-b`, ігнорування `X-User-Id`, розділення з `API_AUTH_TOKEN` |
| **Web О3.2** | `Endpoints/EnrollmentEndpoints.cs`, `Services/EnrollmentService.cs`, `Repositories/EnrollmentRepository.cs` | Фільтрація за власником, однаковий `404`, `PATCH` (`If-Match`/`ETag`, перевірка `decanate_roster` та простроченого `held` -> `409`), `422` при підміні полів, `staff`-захист `/close` (`403` для `user`) |
| **Web О3.3** | `Extensions/ServiceCollectionExtensions.cs`, `Program.cs`, `client/api.js` | Web Bearer-токен зберігається в `sessionStorage`, передається через `Authorization` і видаляється при `logout`; CORS дозволяє лише явно задані origin (`*` заборонено), `Vary: Origin`, облік `OPTIONS` |
| **Web О3.4** | `client/index.html`, `client/api.js` | Повторно виконуваний 7-кроковий `runWebLab3Scenario()` на `:3000`: 2 послідовні прогони в реальному браузері (`7/7` перевірок, `0` помилок) + CORS-перевірки у `verify_all.ps1` |
| **Web О4.1** | `migrations/014_*.sql`, `Repositories/OutboxRepository.cs`, `Services/OutboxPublisherService.cs`, `configs/kafka/topics.sh` | Атомарний запис бізнес-стану й `outbox_events` (`enrollment.created`, `group.full`, `registration.requested`); публікація в Kafka `domain-events` (3 партиції, ключ `student_id`) із `published_at` |
| **Web О4.2** | `Endpoints/EnrollmentEndpoints.cs`, `Endpoints/OperationEndpoints.cs`, `Services/RegistrationOperationService.cs`, `Repositories/OperationRepository.cs` | `POST /registrations` повертає `202` + `Location: /v1/operations/{op}` + `Retry-After`; ідемпотентний повтор через `app-b`; `GET /v1/operations/{op}` (`pending`/`running`/`succeeded`/`failed`, `404` чужому користувачу); `PATCH`/`cancel` під час активної операції -> `409` |
| **Web О4.3** | `external-sim/app.py`, `Services/KafkaRegistrationWorkerService.cs`, `Repositories/OperationRepository.cs` | `external-sim` (`1000–5000` мс, `10%` відмов, `5%` `503`); воркер фіксує `decanate_roster`, `enrollment=confirmed`, `notifications` (`registration.succeeded`/`failed`) і `processed_messages` в одній транзакції |
| **Web О4.4** | `Services/FaultInjector.cs`, `Services/OutboxPublisherService.cs`, `Services/KafkaRegistrationWorkerService.cs`, `tests/EnrollmentService.Tests/WebLab4AsyncOutboxTests.cs` | Спрацювання `publisher_before_send` (перепублікація того самого `event_id`), `after_external_before_commit` (повторний ключ у `external-sim`, 1 ефект і 1 запис у відомості) та `503 Retry-After` (`2` ретраї без позначення `failed`) |
| **Web О4.5** | `client/index.html`, `client/api.js` | Негайне блокування кнопок операції (`у виконанні`), опитування `/v1/operations/{op}` з урахуванням `Retry-After`, відображення фінального `succeeded`/`failed`, сценарій `runWebLab4Scenario()` (`7/7` у Chromium і Node) |

### 5.2 Курс «Розподілені та паралельні обчислення» (РПО)

| Пункт | Реалізація (файл) | Перевірка та результат |
| :--- | :--- | :--- |
| **РПО О1.1** | `Endpoints/EnrollmentRequestEndpoints.cs`, `Services/EnrollmentWorkerPool.cs` | Прийом `202 Accepted` у БД до черги, подальше доведення до `done`/`rejected` |
| **РПО О1.2** | `Queues/MonitorRequestQueue.cs`, `Endpoints/DiagnosticsEndpoints.cs` | `QUEUE_CAPACITY=100`: відсікання перевантаження `429 Retry-After`, `/health` p95 `4.8–6.7` мс ($\le 100$ мс) |
| **РПО О1.3** | `ray_worker/app.py`, `Services/Processing/RayTaskClient.cs` | Повільний I/O (`200–700` мс) винесено у Ray-воркер (або локальний виконавець) **до** транзакції БД |
| **РПО О1.4** | `Repositories/DecanateRepository.cs`, `Services/Processing/RayEffectReceiverService.cs` | SAFE (`FOR UPDATE`): `5/5` місць; UNSAFE (`UNSAFE_MODE=true`): `7–11/5` (гонитва) |
| **РПО О1.5** | `Repositories/EnrollmentRequestRepository.cs`, `Metrics/MetricsCollector.cs` | Монотонні $t_1..t_4$, одноразова фіксація `first_read_at`, 0 порушень |
| **РПО Д1.1** | `Services/EnrollmentWorkerPool.cs` | Обидві моделі (`async_tasks` та `dedicated_threads`) обробили по 20 заявок без втрат |
| **РПО Д1.2** | `Metrics/MetricsCollector.cs`, `Services/EnrollmentWorkerPool.cs` | Закон Літтла $L = \lambda W$: розбіжність інтеграла `0.15–0.25%`, семплера `0.10–1.30%` |
| **РПО Д1.3** | `Queues/MonitorRequestQueue.cs`, `Queues/ChannelRequestQueue.cs` | `custom_monitor` та `system_channel` успішно обробили по 20 заявок |
| **РПО Д1.4** | `Http/GracefulShutdownMiddleware.cs`, `Services/EnrollmentWorkerPool.cs` | `SIGTERM`: нові -> `503`, усі `10/10` прийнятих доведено до `done` за ~`1.56–2.20` с |
| **РПО О2.1** | `Endpoints/ComputeEndpoints.cs`, `Services/Compute/ComputeWorkerProcess.cs` | Bearer-захист, межі $[0, T]$, обчислення в процесах ОС (`workers=1/2/4`, похибка $\le 10^{-6}$) |
| **РПО О2.2** | `Services/Compute/C10IntensityMath.cs`, `scripts/measure_compute.ps1` | При подвоєнні $n$ похибка падає в `4.0000` раза ($O(h^2)$) проти $I_{\text{ref}}$ |
| **РПО О2.3** | `Services/Compute/ComputeWorkerProcess.cs`, `docs/architecture-and-experiments.md` | `dotnet-trace` + `naive -> composite`: прискорення `2.139x` ($p=1$), $S_{\text{med}}(4)=2.960$ (`E_med=0.740`), 3 прогони та розкид задокументовано |
| **РПО О2.4** | `Services/Compute/ParallelComputeService.cs`, `Services/Compute/ComputeWorkerProcess.cs` | `MemoryMappedFile`: `local` і `lock` точні, `none` втрачає оновлення (похибка `540.96` при $n=10^7$, `580.76` при $n=2\cdot 10^6$) |
| **РПО О3.1** | `ray_worker/app.py`, `Services/Processing/RayTaskClient.cs`, `compose.yaml` | `ray-head` (`0 CPU`) + `ray-worker` (`4 CPU`, `alive_nodes=2`, `worker_id=ray:ray-worker:pid-...`), порт `127.0.0.1:8266`, `/dispatch` перевіряє `Bearer` (`401`) і `X-Ray-Internal-Secret` (`403`), підтримка `DPC_EXECUTION_BACKEND=local|ray` |
| **РПО О3.2** | `Services/EnrollmentWorkerPool.cs` | `_dequeueGate` звільняється одразу після отримання слота й вилучення заявки, а слот `IN_FLIGHT_LIMIT` утримується до завершення задачі (`max_in_flight_observed=2` на 6 задачах) |
| **РПО О3.3** | `Services/Processing/RayEffectReceiverService.cs`, `Repositories/EnrollmentRequestRepository.cs`, `Services/Processing/EnrollmentRequestProcessor.cs` | Атомарне збереження в `dpc_applied_effects` (`pg_advisory_xact_lock`), захист зафіксованих `done`/`rejected` від перезапису статусом `failed` при втраті відповіді Ray |
| **РПО О3.4** | `ray_worker/app.py`, `Services/FaultInjector.cs` | Файловий прапорець `/faults/after_effect_before_ack`: збій після запису ефекту до ack, повтор Ray завершився ідемпотентно (`delivery_count=2`, `roster_count=1`) |
| **РПО О4.1** | `tools/generate_parquet.py`, `compose.yaml` | Генератор Parquet із `pyarrow 19.0.1`: `control` (`20` рядків, `DISC-005=0`) та `main` (`2 000 000` рядків, `seed=42`, `hot_share=0.4` = `800 000` на `DISC-001`, `DISC-024=0`, `102.08 MB`, `16` файлів) |
| **РПО О4.2** | `spark/jobs/report.py`, `spark/runner.py`, `Endpoints/ReportEndpoints.cs`, `Services/SparkReportService.cs`, `Repositories/SparkReportRepository.cs` | Агрегований звіт за дисциплінами і факультетами (`SortMergeJoin` + `HashAggregate`), `POST /v1/reports/main/refresh` (`202`/`409`), `GET /v1/reports/main` із `explain("formatted")` і метриками стадій `tools/spark_stages.py` |
| **РПО О4.3** | `spark/reference_calc.py`, `Endpoints/ReportEndpoints.cs`, `tests/EnrollmentService.Tests/DpcLab4SparkReportTests.cs` | Незалежний еталон (`pyarrow` + Python) через `GET /v1/reports/main/reference`: `diffs = 0` на `control` і `main` (`baseline` та `salting`), збереження нульової дисципліни |
| **РПО О4.4** | `spark/jobs/report.py`, `configs/spark/spark-defaults.conf`, `docs/architecture-and-experiments.md` | Усунення перекосу ключів (`salting`, `salt_buckets=8`, `AQE=false`, `autoBroadcastJoinThreshold=-1`): перекіс Stage 4 за записами впав із `895 240` / `76 191.5` (`11.75x`) до `223 625` / `124 003` (`1.80x`) за 3 прогонами на режимі |
| **РПО О4.5** | `compose.yaml`, `tools/spark_stages.py`, `scripts/verify_all.ps1` | Примусова зупинка `spark-worker-1` під час задачі `main` (`app-20261130075701-0008`, `ExecutorLostFailure`, `failed_tasks=2` у Stage 2) автоматично перерахувалась уцілілим `executor 0`: `state=done`, `15502.76 мс`, `diffs=0` |

---

## 6. Експерименти та перевірка

### 6.1 Команди повного відтворення

```powershell
# 1. Валідація контракту OpenAPI 3.1 (Spectral CLI)
npx --yes @stoplight/spectral-cli lint openapi.yaml --fail-severity=warn

# 2. Модульні та інтеграційні тести xUnit (ізольована БД dpc_c10_test)
dotnet test tests/EnrollmentService.Tests/EnrollmentService.Tests.csproj --configuration Release

# 3. Заміри обчислень ЛР2 (окремі процеси ОС + shared memory)
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/measure_compute.ps1

# 4. Відтворення емпіричної вибірки N=500 (empirical_metrics_500.json)
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/measure_metrics_500.ps1

# 5. Повна контейнерна E2E-перевірка ЛР1–ЛР4 (включаючи Kafka/outbox/external-sim, Spark salting і worker-1 failure)
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/verify_all.ps1
```

Контрактні сценарії перевірки описано в [checks.yaml](checks.yaml), а повні таблиці експериментів і розкид вимірювань — у [docs/architecture-and-experiments.md](docs/architecture-and-experiments.md).

### 6.2 Підсумкові фактичні результати

| Експеримент / Перевірка | Зафіксований результат |
| :--- | :--- |
| **OpenAPI та xUnit** | Spectral CLI: `0` помилок / `0` попереджень; `dotnet test`: `214/214` (`Passed=214, Failed=0, Skipped=0`) |
| **Web О2.1 (500 студентів на 25 місць)** | `500` конкурентних запитів на `app-a`/`app-b` за `0.762 с`: `25×201` (`app-a=12, app-b=13`) + `475×409`, `0` інших, `available=0, taken=25/25, invariant_holds=true` |
| **Web О2.2–О2.4 (ідемпотентність і збій)** | Повтор `Idempotency-Key` після збою `after_commit_before_response` через другий примірник повертає збережений `201 Created` без дубля |
| **Web ЛР3 (`runWebLab3Scenario()`, `:3000`)** | 2 послідовні прогони в реальному браузері (`7/7` перевірок кожен, очищення запису і відновлення сесії `student-1`) + `24` CORS-перевірки (`0` збоїв) |
| **Web ЛР4 (Outbox / Kafka / `external-sim` / UI)** | Нормальний прогін (`202` -> `running` -> `succeeded`, `confirmed v2`, `effects=1`, `notifications=1`), збої `publisher_before_send` та `after_external_before_commit` (`exit 137`, без втрат і дублів), `503` (2 ретраї -> `succeeded`), відмова за заборгованістю (`failed`, `held` збережено), `runWebLab4Scenario()` у реальному Chromium (`7/7` + клік UI) |
| **РПО О1.4 та вибірка `N=500`** | SAFE `5/5`, UNSAFE `7–11/5`; `empirical_metrics_500.json`: `done=150, rejected=350, failed=0, monotonic_order_violations=0`, `POST 202` p50 `3.2` мс |
| **РПО ЛР2 (`POST /v1/compute`)** | $O(h^2)$ (`4.0000x`), $S_{\text{med}}(4)=2.960$ (`0.4918–0.5271 с`), оптимізація `2.139x` ($p=1$), `none` втрачає оновлення (`abs_err=540.96` при $n=10^7$) |
| **Ray ЛР3 та `DPC_EXECUTION_BACKEND`** | `ray`: `worker_id=ray:ray-worker:pid-...`; `local`: `worker_id=inproc:app-a`; `IN_FLIGHT_LIMIT=2` (`max_in_flight_observed=2`); після збою до ack: `delivery_count=2`, `roster_count=1` |
| **РПО ЛР4 (Spark `main` 2M рядків)** | `diffs=0` vs еталон у всіх 6 прогонах `baseline`/`salting`; перекіс Stage 4 (`16` задач) за записами знижено з `895 240` (`11.75x`) до `223 625` (`1.80x`), загальний час `15.08–15.22 с` (`baseline`) vs `15.41–15.69 с` (`salting`); після `kill spark-worker-1` задача завершилась (`15502.76 мс`, `diffs=0`) |

---

## 7. Обмеження та відтворення контрольованих збоїв

- **Відтворення збоїв Web ЛР2/ЛР4 та РПО ЛР3**:
  - **Збій `after_commit_before_response` (Web О2.3)** та **`after_effect_before_ack` (РПО О3.4)**: увімкнути `FAULTS=on` і `ALLOW_TEST_OVERRIDES=true` на `app-a`/`app-b`, створити `faults/after_commit_before_response` або `faults/after_effect_before_ack`, зафіксувати `fault.hit` і ідемпотентний повтор.
  - **Збої `publisher_before_send` та `after_external_before_commit` (Web О4.4)**: увімкнути `FAULTS=on` на `outbox-publisher` і `kafka-worker`, створити `faults/publisher_before_send` (аварійний вихід `137` до Kafka `ProduceAsync`, автоперезапуск і публікація того самого `event_id`) або `faults/after_external_before_commit` (`exit 137` після `200 OK` від `external-sim` до транзакції БД, ретрай через `Idempotency-Key` з `"event": "repeat"` і 1 записом у відомості).
  - **Тимчасова недоступність зовнішньої системи (`503`)**: `POST http://127.0.0.1:8090/admin/unavailable?seconds=3`.
  - **Відмова Spark-воркера (РПО О4.5)**: під час активної задачі на `main` виконати `docker compose kill spark-worker-1`, переконатися в `state=done` і `diffs=0`, потім повернути воркер через `docker compose up -d spark-worker-1`.
  - **Вимкнення та відновлення**: видалити залишкові файли в `faults/`, повернути `FAULTS=off` і `ALLOW_TEST_OVERRIDES=false`, перестворити змінені контейнери через `docker compose up -d --force-recreate`.
- **Відомі обмеження**:
  - Типові секрети в `compose.yaml` призначені лише для локального стенду.
  - Додаткові пункти `Д4.x` (CloudEvents, AsyncAPI, наскрізний tracing у Kafka, DLQ, порівняння методів skew/broadcast/atomic swap) і завдання ЛР5–ЛР6 не входять до обсягу ЛР4 та не реалізовані.
  - У `scripts/verify_all.ps1` клієнтські сценарії `runWebLab3Scenario()` та `runWebLab4Scenario()` автоматизовано виконуються через `Node.js` (`node:vm`), а інтерактивний UI додатково перевірено в реальному браузері Chromium.

---

## 8. Внесок учасників, використані бібліотеки та декларація про ШІ

- **Авторський внесок**: проєкт виконано індивідуально студентом Зінківським Т. Є. (ІТІНФ-23-2) — схема БД (`001`–`014`), OpenAPI 3.1, серверне API, контури Kafka Outbox / Ray / Spark 3.5.5, клієнт JS, тести xUnit і скрипти верифікації.
- **Використані бібліотеки та інструменти**:
  - `.NET 8.0 / ASP.NET Core` — HTTP Minimal API, DI, хостинг воркерів і middleware автентифікації.
  - `Npgsql 8.0.3` — прямий доступ до PostgreSQL без ORM із керуванням транзакціями та `FOR UPDATE` / advisory-блокуваннями.
  - `Confluent.Kafka 2.6.1` та `Apache Kafka 3.9.0` (KRaft) — продюсер `outbox-publisher` та консюмер `kafka-worker` з `processed_messages`.
  - `System.Threading.Channels` — обмежена буферизована черга заявок РПО в пам'яті (`ChannelRequestQueue`).
  - `PostgreSQL 16` та `Nginx 1.27` — реляційне сховище (ідемпотентність, outbox, операції, сповіщення, відомість) і балансування `least_conn`.
  - `PySpark 3.5.5` (`Apache Spark 3.5.5`) та `PyArrow 19.0.1` — генератор Parquet, пакетна обробка з перекосом/salting і незалежний еталон без Spark.
  - `Ray 2.38.0`, `FastAPI 0.115.x`, `Uvicorn 0.32/0.34`, `httpx 0.27.2` — розподілене виконання задач РПО ЛР3 та симулятор `external-sim`.
  - `xUnit 2.8.1`, `Xunit.SkippableFact 1.5.85`, `Microsoft.NET.Test.Sdk 17.10.0` та `Microsoft.AspNetCore.Mvc.Testing 8.0.3` — модульні, інтеграційні та E2E-тести.
  - `@stoplight/spectral-cli@6.11.1`, `Docker Compose v2`, `Node.js` — лінтинг OpenAPI 3.1, оркестрація 15 контейнерів і роздача/прогін JS-клієнта.
- **Декларація про використання ШІ**: генеративні моделі ШІ застосовувалися як допоміжний інструмент для структурування коду, шаблонних тестів і документації; усі архітектурні рішення, SQL-транзакції, правила безпеки та результати експериментів перевірено вручну й підтверджено запуском `dotnet test`, `scripts/measure_compute.ps1`, real-browser перевіркою та `scripts/verify_all.ps1`.
