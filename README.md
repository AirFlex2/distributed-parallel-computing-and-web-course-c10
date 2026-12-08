# Об'єднаний навчальний проєкт С10: «Запис на вибіркові дисципліни»
**Лабораторні роботи №1–4: Web + РПО** (`.NET 8`, `PostgreSQL 16`, `Nginx`, `Kafka 3.9 KRaft`, `Python Ray 2.38`, `Apache Spark 3.5.5`, `Docker Compose`, `JavaScript ES6+`)

---

## 1. Курс і тема

- **Дисципліни та реалізований обсяг**:
  - **«Обмін даними у Web-застосунках»**: ЛР1 (`О1.1–О1.7`, `Д1.1–Д1.5`), ЛР2 (`О2.1–О2.4`), ЛР3 (`О3.1–О3.4`), ЛР4 (`О4.1–О4.5`).
  - **«Розподілені та паралельні обчислення» (РПО)**: ЛР1 (`О1.1–О1.5`, `Д1.1–Д1.4`), ЛР2 (`О2.1–О2.4`), ЛР3 (`О3.1–О3.4`), ЛР4 (`О4.1–О4.5`).
  - *Додаткові пункти **Д2.x**, **Д3.x**, **Д4.x** обох курсів, а також завдання **ЛР5–ЛР6** не реалізовувалися.*
- **Тема**: **С10. Запис на вибіркові дисципліни**.
- **Виконавець**: **Зінківський Тимур Євгенійович**, група **ІТІНФ-23-2** (індивідуальне виконання за погодженням викладача).

---

## 2. Проєкт

- **Предметна суть та ролі**: платформа запису студентів на навчальні групи вибіркових дисциплін і формування відомості деканату (`decanate_roster`). Ролі у Web-контурі: `user` (студент — власні записи й операції) та `staff` (працівник деканату — перегляд студентів і закриття груп `POST /v1/groups/{id}/close`); у контурі РПО діє окремий службовий токен `API_AUTH_TOKEN`.
- **Головна операція, спільний ресурс та інваріанти**:
  - Головна операція Web (`POST /v1/enrollments` з `Idempotency-Key`) в одній транзакції перевіряє правила, зменшує залишок місць у спільному ресурсі `discipline_group` (`available >= 0`, `VIEW group_seats`: $\text{taken} \le \text{seats}$) і створює запис `held` (15 хв).
  - Доменні інваріанти С10: піввідкрите часове вікно $[opens\_at, closes\_at)$ у `Europe/Kyiv`, не більше $K = 5$ активних дисциплін, сума кредитів $\le 30.0$ ЄКТС (`NUMERIC(3,1)`), заборона повторного запису студента на ту саму дисципліну, `closed = false`.
  - Узгодженість спільного проєкту С10 (§6 картки теми): Web приймає запис і списує вільне місце один раз при резервуванні (`held`), а фонова реєстрація (`POST /v1/enrollments/{id}/registrations` або контур РПО) вносить запис у `decanate_roster` і переводить `enrollment` у `confirmed` **без повторного списання місця** (спільні ідентифікатори `student_id`, `group_id`, `request_id` / `operation_id`).
- **Зміст чисельної задачі РПО ЛР2**: паралельне інтегрування методом трапецій у процесах ОС функції інтенсивності потоку заявок після відкриття вікна $\lambda(t) = B + A e^{-t/\tau}$ на $[0, T]$ ($A=50$, $B=5$, $\tau=10$, $T=60$) з аналітичною первісною $F(t) = B t - A\tau e^{-t/\tau}$ ($I_{\text{ref}}(0,60) = 798.7606239117$).
- **Зміст пакетного звіту РПО ЛР4**: розрахунок у Apache Spark заповненості груп за дисциплінами та факультетами поверх історії `enrollments_history` і довідника `disciplines` у Parquet (з гарячим ключем `DISC-001` = `40%` та дисципліною без записів) зі звіркою проти незалежного Python/PyArrow-еталона.

---

## 3. Архітектура

### 3.1 Компоненти, взаємодія та шлях запиту/події

```mermaid
flowchart LR
    Client["Web UI :3000<br>(JS ES6+)"] -->|CORS + Bearer| Nginx["Nginx :8080 / :8000<br>(least_conn & dpc_backend)"]
    Nginx -->|"/v1/auth, /v1/enrollments,<br>/v1/operations, /v1/reports,<br>/v1/disciplines, /v1/groups"| WebNodes["app-a :8001 & app-b :8002<br>(.NET 8 Minimal API)"]
    Nginx -->|"/v1/enrollment-requests,<br>/v1/compute, /metrics"| AppA["app-a (Черга Д1/РПО)"]
    WebNodes --> Postgres[("PostgreSQL 16 :5432<br>outbox_events, operations,<br>notifications, spark_report_runs")]
    Postgres --> Publisher["publisher (.NET --publisher)"]
    Publisher -->|"Kafka domain-events<br>(3 партиції, key=entity_id)"| Kafka["Apache Kafka 3.9 (KRaft)"]
    Kafka --> Worker["worker (.NET --worker)<br>+ processed_messages"]
    Worker -->|"POST /registrations + Idempotency-Key"| ExtSim["external-sim :8000 (host :8090)<br>(FastAPI /registrations)"]
    Worker -->|"decanate_roster + notifications"| Postgres
    AppA -->|"DPC_EXECUTION_BACKEND=ray"| RayHead["ray-head 127.0.0.1:8266"]
    RayHead --> RayWorker["ray-worker & ray-worker-2<br>(по 2 CPU)"]
    WebNodes -->|"POST /refresh, GET /reference"| SparkRunner["spark-runner :8000 (host :8095)<br>(PySpark 3.5.5 + PyArrow)"]
    SparkRunner --> SparkMaster["spark-master (:7077 / :8080)"]
    SparkMaster --> SparkW["spark-worker-1 & spark-worker-2<br>(по 2 CPU / 1536 MiB)"]
    SparkRunner --> ParquetData[("/data/datasets (control / main)")]
```

- **Шлях синхронного й подійного запиту (Web)**: клієнт (`:3000`) звертається лише до `nginx` (`:8080`, `least_conn` між `app-a` і `app-b`). `POST /v1/enrollments` фіксує `enrollment(held)` і доменну подію `enrollment.created` (та `group.full` при `available = 0`) у `outbox_events`. `POST /v1/enrollments/{id}/registrations` створює `operations(pending)` та подію `registration.requested`, повертаючи `202 Accepted` із `Location: /v1/operations/{op}` і `Retry-After`. Процес `publisher` вичитує `outbox_events` (`FOR UPDATE SKIP LOCKED`) і після підтвердження брокера Kafka ставить `published_at`. Процес `worker` викликає `external-sim` поза транзакцією БД з ключем `operation_id`, після чого в одній транзакції фіксує `processed_messages(handler_id, event_id)`, `decanate_roster`, `enrollment(confirmed)`, стан `operations`, подію `registration.done` та запис у `notifications`, і лише тоді комітить offset у Kafka.
- **Шлях задач і звітів (РПО)**: `POST /v1/enrollment-requests` (`:8000` -> `app-a`) ставить заявку в обмежену чергу пам'яті (`QUEUE_CAPACITY`, `IN_FLIGHT_LIMIT`), звідки задача передається у кластер Ray (`ray-head` -> `ray-worker`, `ray-worker-2`); воркер Ray виконує повільну перевірку (200–700 мс) і викликає приймач `/v1/internal/ray-effect-receiver` (з підтримкою `RECEIVER_DELAY_MS` поза транзакцією), який атомарно фіксує ефект у `dpc_applied_effects` + `decanate_roster`. Відповіді `POST`/`GET /v1/enrollment-requests*` публікують узгоджені поля `status`/`state` (та `rejection_reason`/`reason`), а `nginx.conf` резервує `GET`/`HEAD /v1/enrollment-requests/{id}` через `app-b` після зупинки `app-a` (Д1.4), залишаючи `POST` і `/metrics` виключно на `app-a`. Пакетний звіт `/v1/reports/main*` оркеструється через `spark-runner` на кластері Spark 3.5.5 із публікацією стану в PostgreSQL.

### 3.2 Основні маршрути API ([openapi.yaml](openapi.yaml))

| Контур | Метод і шлях | Короткий опис |
| :--- | :--- | :--- |
| **Auth / Web ЛР3** | `POST /v1/auth/login`, `POST /v1/auth/logout`, `GET /v1/me` | Вхід за `login`/`username` та `password`, непрозорий токен `wbt_...` у БД, негайний серверний відклик при `logout` |
| **Каталог і записи Web** | `GET /v1/disciplines`, `GET /v1/students*`, `POST/GET /v1/enrollments`, `GET/PATCH /v1/enrollments/{id}`, `POST /v1/groups/{id}/close` | Курсорна пагінація, резервування з `Idempotency-Key`, `404`-паритет власника, `PATCH` групи, закриття групи роллю `staff` (`403` для `user`) |
| **Операції Web ЛР4** | `POST /v1/enrollments/{id}/registrations`, `GET /v1/operations/{op}`, `POST .../confirm`, `POST .../cancel` | Асинхронна реєстрація (`202` + `Location` + `Retry-After`), опитування стану власником, підтвердження та скасування |
| **Черга, обчислення і Spark (РПО)** | `POST/GET /v1/enrollment-requests`, `GET /v1/group-seats*`, `GET /v1/decanate-roster`, `POST /v1/compute`, `POST /v1/reports/main/refresh`, `GET /v1/reports/main*`, `GET /health`, `GET /metrics` | Черга РПО (`202`/`429`/`503`), інтеграл у процесах ОС, звіти Spark та PyArrow-еталон, живучість без БД і метрики Літтла |

---

## 4. Структура репозиторію

### 4.1 Каталоги й файли за шарами

| Каталог / файл | Призначення |
| :--- | :--- |
| `src/EnrollmentService/Domain/` | Предметні правила С10 та чисті функції часу/лімітів (`EnrollmentDomainRules`, `EnrollmentPolicy`, `Entities`, `ServiceResult`) |
| `src/EnrollmentService/Contracts/` та `Infrastructure/` | DTO-контракти Web/РПО (`WebDtos`, `DpcDtos`) та конфігурація `ServiceOptions` |
| `src/EnrollmentService/Endpoints/` та `Http/` | Маршрути Minimal API, middleware (`BearerAuth`, `RequestIdentity`, `GracefulShutdown`) і маппер RFC 9457 `ProblemDetailsMapper` |
| `src/EnrollmentService/Queues/` та `Metrics/` | Обмежені черги (`MonitorRequestQueue`, `ChannelRequestQueue`) і збір перцентилів/закону Літтла (`MetricsCollector`) |
| `src/EnrollmentService/Services/` | Бізнес-сервіси, `OutboxPublisherService`, `KafkaRegistrationWorkerService`, `SparkReportService`, `Compute/*`, `Processing/*` (Ray) |
| `src/EnrollmentService/Repositories/` | Прямі SQL-запити `Npgsql` без ORM (`Auth`, `Enrollment`, `Group`, `Operation`, `Outbox`, `EnrollmentRequest`, `Decanate`, `SparkReport`) |
| `migrations/` та `configs/` | Версіоновані SQL-міграції `001`–`015` із контролем SHA-256 (включно з виділеною групою `DISC-STAFF-CLOSE` для `staff-action`); конфіги `configs/kafka/topics.sh`, `configs/spark/spark-defaults.conf` |
| `external-sim/`, `ray_worker/`, `spark/`, `tools/` | Симулятор деканату FastAPI, диспетчер і воркери Ray (`ray-worker`, `ray-worker-2`), `spark-runner` + `jobs/report.py` + `reference_calc.py`, генератор Parquet і `spark_stages.py` |
| `client/` | Окремий браузерний клієнт ES6+ поза Docker Compose (`index.html`, `api.js`, `serve.mjs`, `start_client.ps1|.sh`) |
| `tests/`, `scripts/`, `docs/` | 239 тестів xUnit (`EnrollmentService.Tests`), скрипти верифікації й замірів, технічний додаток [docs/architecture-and-experiments.md](docs/architecture-and-experiments.md) |

### 4.2 Перевикористання та адаптація стартових каркасів (§1.4)

- **`checks.yaml`**: зведено з `joint/checks-template.yaml` та `checks.example.yaml` обох курсів в єдину конфігурацію (`web` із заявленими `О1.5, О1.6, Д1.1–Д1.5, О2.3–О2.4, О3.3–О3.4, О4.4–О4.5` і `roles.staff-action: POST /v1/groups/DISC-STAFF-CLOSE/close`; `dpc` із `О1.5, Д1.1–Д1.4, О2.2, О3.2, О4.1, О4.4–О4.5`; наскрізний `scenario` на групі `DISC-AI-02`).
- **Каркас Web ЛР4 (`a-kovt/web-interactions-course`)**: перевикористано та адаптовано під С10 `external-sim/app.py` (`POST /registrations`, затримка 1–5 с, `10%` відмов «Академічна заборгованість», `5%` `503`) і `configs/kafka/topics.sh` (`domain-events`, 3 партиції).
- **Каркас РПО ЛР4 (`a-kovt/distributed-parallel-computing-course`)**: адаптовано `spark/runner.py` (доповнено маршрутом `/reference`), `configs/spark/spark-defaults.conf` та `tools/spark_stages.py` (викликається автоматично під час звіту і у `verify_all.ps1`).

---

## 5. Збирання й запуск

### 5.1 Передумови та ресурси

- **Версії ПЗ**: `Docker Engine >= 24.0`, `Docker Compose v2 >= 2.20`, `.NET SDK >= 8.0` (для локальних тестів), `Node.js >= 20.0` (для клієнта `:3000` і Spectral), `PowerShell (pwsh) >= 7.4`.
- **Ресурси**: мінімум `4` логічні ядра CPU та `6 ГБ` вільної ОЗУ (`8+ ГБ` рекомендовано для одночасної роботи Spark + Kafka + Ray + PostgreSQL + .NET; заміри проведено на `AMD Ryzen 7 5700X3D` 8C/16T, WSL2 `16 CPU / 15.58 GiB RAM`).
- **Вільні порти**: `3000` (клієнт), `5432` (PostgreSQL), `8080` та `8000` (Nginx Web/РПО), `8001` (`app-a`), `8002` (`app-b`), `127.0.0.1:8090` (`external-sim`), `127.0.0.1:8095` (`spark-runner`), `127.0.0.1:8266` (`ray-head`), `127.0.0.1:8280` (`spark-master` UI), `127.0.0.1:4040` (Spark App UI), `127.0.0.1:9094` (Kafka external).

### 5.2 Команди збирання, міграцій, генераторів і клієнта

Міграції `001`–`015` та початкові дані застосовуються автоматично при старті `app-a`/`app-b` (`DatabaseInitializer`). Шаблон змінних середовища — у [.env.example](.env.example).

```powershell
# 1. Збирання образів і запуск усього стека (15 постійних сервісів + одноразовий broker-init)
docker compose up -d --build

# 2. Генерація контрольного (20 рядків) та основного (2 000 000 рядків, hot-share=0.4) наборів Parquet
docker compose exec spark-runner python /tools/generate_parquet.py --preset control --out /data/datasets/control
docker compose exec spark-runner python /tools/generate_parquet.py --preset main --rows 2000000 --hot-share 0.4 --seed 42 --parts 16 --out /data/datasets/main

# 3. Запуск окремого браузерного клієнта поза Docker Compose (http://localhost:3000 -> Nginx http://localhost:8080)
pwsh client/start_client.ps1
```

### 5.3 Основні змінні середовища та порівняльні режими

| Змінна | За замовчуванням | Призначення |
| :--- | :--- | :--- |
| `REGISTRATION_EXECUTION_MODE` | `kafka_outbox` | Канал `/registrations`: `kafka_outbox` (Web ЛР4) або `dpc_queue` (черга РПО ЛР1–ЛР3; до-ЛР4 стан також на коміті `92cb00b`) |
| `KAFKA_BOOTSTRAP_SERVERS` / `KAFKA_DOMAIN_EVENTS_TOPIC` | `broker:9092` / `domain-events` | Адреса брокера Kafka та топік доменних подій (3 партиції) |
| `EXTERNAL_SIM_URL` / `OPERATION_RETRY_AFTER_SECONDS` | `http://external-sim:8000` / `2` | Симулятор зовнішньої системи деканату та заголовок `Retry-After` |
| `SIM_REJECT_SHARE` / `SIM_ERROR_SHARE` | `0.10` / `0.05` | Частка предметних відмов і тимчасових `503` симулятора (`SIM_REJECT_SHARE=0` — без імітованих відмов) |
| `DPC_EXECUTION_BACKEND` (`EXECUTION`) / `IN_FLIGHT_LIMIT` | `ray` / `3` | Бекенд задач РПО (`ray` або `local`) та ліміт одночасно активних задач у Ray |
| `RECEIVER_DELAY_MS` | `0` | Додаткова затримка (мс) у приймачі ефектів Ray поза транзакцією БД для дослідів `IN_FLIGHT_LIMIT` (О3.2) |
| `QUEUE_CAPACITY` / `WORKERS` | `100` / `3` | Місткість обмеженої черги РПО та кількість воркерів |
| `EXECUTION_MODEL` / `QUEUE_ENGINE` | `async_tasks` / `custom_monitor` | Модель виконання (`async_tasks` \| `dedicated_threads`) і черга (`custom_monitor` \| `system_channel`) |
| `SPARK_RUNNER_URL` / `SPARK_DEFAULT_PARTITIONS` | `http://spark-runner:8000` / `16` | Сервіс запуску задач Spark 3.5.5 та базова кількість shuffle-партицій |
| `API_AUTH_TOKEN` (`API_TOKEN`) | `secret-c10-token-2026` | Службовий Bearer-токен контуру РПО (`GET /metrics` є публічним службовим маршрутом) |
| `AUTH_TOKEN_TTL_MINUTES` / `CORS_ALLOWED_ORIGINS` (`CLIENT_ORIGIN`) | `120` / `localhost:3000,8081,8083` | Строк дії Web-сесій `wbt_...` і явний білий список Origin (без `*`) |
| `ALLOW_TEST_OVERRIDES` / `FAULTS` / `RESOURCE_MODE` (`UNSAFE_MODE`) | `false` / `on` / `locked` (`false`) | Дозвіл `/v1/admin/reset`, ін'єкція збоїв у `/faults/*` та режим блокування спільного ресурсу ЛР1 (`unprotected` лише за `ALLOW_TEST_OVERRIDES=true`) |

Демо-облікові записи Web: `student-1`..`student-3`, `student-web-o21-001`..`500` (`role=user`, пароль `StudentPass2026!`); `staff-1`, `deanery` (`role=staff`, пароль `StaffPass2026!`). Службовий токен РПО: `secret-c10-token-2026`.

---

## 6. Лабораторні роботи (ЛР1–ЛР4)

Повні протоколи вимірювань і діаграми наведено у [docs/architecture-and-experiments.md](docs/architecture-and-experiments.md). Єдина команда повної перевірки всіх робіт: `pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/verify_all.ps1`.

### 6.1 Лабораторна робота №1 (Web `О1.1–О1.7`, `Д1.1–Д1.5` | РПО `О1.1–О1.5`, `Д1.1–Д1.4`)

- **Ключові результати**: обмежена черга `MonitorRequestQueue` синхронізована через `lock` + `Monitor.Wait`/`Monitor.PulseAll` (коли черга порожня, воркер засинає без зайнятого очікування; параметри досліду: `QUEUE_CAPACITY=100`, `WORKERS=3`, `50` одночасних клієнтів, тривалість `8 с`); p95 `GET /health` під піковим навантаженням і `429` backpressure становить `4.8–6.7 мс` ($\le 100$ мс); у `SAFE`-режимі інваріант місць `5/5` збережено, в `UNSAFE` зафіксовано перевищення `7–11/5`; розбіжність закону Літтла $L = \lambda W$ з інтегралом черги `0.15–0.25%`, з 100 мс семплером — `0.10–1.30%`; після `SIGTERM` за повної черги (`QUEUE_CAPACITY=100`) нові запити отримують `503`, усі `103/103` прийнятих заявок дренуються за ~`16 с` (`ExitCode=0`), а кінцеві стани лишаються доступними за `GET /v1/enrollment-requests/{id}` через резервний `app-b`.

| Пункт | Де реалізовано | Як перевірити |
| :--- | :--- | :--- |
| **Web О1.1–О1.4** | `Domain/EnrollmentDomainRules.cs`, `Services/EnrollmentService.cs`, `migrations/001`–`010`, `openapi.yaml` | `npx @stoplight/spectral-cli lint openapi.yaml`; `POST /v1/enrollments` -> `201` + `Location` (`400`/`404`/`409`/`422`) |
| **Web О1.5–О1.7** | `Repositories/EnrollmentRepository.cs`, `nginx.conf`, `client/api.js`, `client/serve.mjs` | Обхід усіх сторінок `next_cursor` у клієнті `:3000`, битий курсор -> `400`, `least_conn` між `app-a`/`app-b`, JSON-лог |
| **Web Д1.1–Д1.5** | `Domain/EnrollmentDomainRules.cs`, `Http/RequestIdentityMiddleware.cs`, `tests/.../BusinessErrorStatusTests.cs` | `dotnet test` (вікно `Europe/Kyiv` з DST, `numeric(3,1)` `30.0` vs `30.5`, RFC 9457, `traceparent -> trace_id`) |
| **РПО О1.1–О1.5** | `Endpoints/EnrollmentRequestEndpoints.cs`, `Queues/MonitorRequestQueue.cs`, `Metrics/MetricsCollector.cs` | `pwsh scripts/measure_metrics_500.ps1` (`N=500`, `done=150`, `failed=0`, `p50/p95/p99` у `GET /metrics`) |
| **РПО Д1.1–Д1.4** | `Services/EnrollmentWorkerPool.cs`, `Queues/MonitorRequestQueue.cs`, `Http/GracefulShutdownMiddleware.cs` | Розділи 7–9 `scripts/verify_all.ps1` (`async_tasks` vs `dedicated_threads`, закон Літтла, `SIGTERM` -> `503` + drain) |

### 6.2 Лабораторна робота №2 (Web `О2.1–О2.4` | РПО `О2.1–О2.4`)

- **Ключові результати**: для захисту спільного лічильника місць обрано песимістичне блокування рядків у канонічному порядку `student -> discipline_group` (`FOR UPDATE`) з умовним декрементом `available > 0`, оскільки за високої конкуренції за «гарячу» групу воно серіалізує оновлення без хвиль повторних транзакцій та deadlocks; при штурмі 500 студентів на 25 місць через `app-a` і `app-b` отримано рівно `25 × 201 Created` та `475 × 409 Conflict` (`available = 0`, `invariant_holds = true`). У `POST /v1/compute` для $\lambda''(t) = \frac{A}{\tau^2}e^{-t/\tau}$ аналітична межа похибки методу трапецій становить $|E_T| \le \frac{T^3}{12 n^2}\max_{[0,T]}|\lambda''(t)| = \frac{60^3}{12 n^2}\cdot\frac{50}{10^2} = \frac{9000}{n^2}$ (тому при $n \ge 10^5$ похибка $< 10^{-6}$, що обґрунтовує допуск звірки `1e-6`, а при подвоєнні $n$ спадає рівно у `4.000` раза, $O(h^2)$); на $n = 2.5\cdot 10^8$ ($T_1 = 1.5296\text{ с} \ge 1\text{ с}$) прискорення $S_{\text{med}}(2) = 1.689$, $S_{\text{med}}(4) = 2.960$ ($E = 0.740$), оптимізація `naive -> composite` дала `2.139x` ($p=1$); у `mode=none` при $p=4$ втрачається ~`67.7%` суми проти точних `lock` та `local`.

| Пункт | Де реалізовано | Як перевірити |
| :--- | :--- | :--- |
| **Web О2.1–О2.2** | `Services/EnrollmentService.cs`, `Repositories/EnrollmentRepository.cs`, `migrations/011_*.sql`, `013_*.sql` | Розділ 11 `scripts/verify_all.ps1` (500 конкурентних POST на `:8001`/`:8002`; повтор `Idempotency-Key` -> `201`, інше тіло -> `422`) |
| **Web О2.3–О2.4** | `Services/FaultInjector.cs`, `Endpoints/EnrollmentEndpoints.cs`, `client/api.js` | Прапорець `faults/after_commit_before_response` за `FAULTS=on` (`fault.hit` + ретрай з backoff + jitter у клієнті) |
| **РПО О2.1–О2.4** | `Endpoints/ComputeEndpoints.cs`, `Services/Compute/ParallelComputeService.cs`, `ComputeWorkerProcess.cs` | `pwsh scripts/measure_compute.ps1` (`n` vs `2n`, 3 прогони без профайлера, `dotnet-trace`, `none`/`lock`/`local`) |

### 6.3 Лабораторна робота №3 (Web `О3.1–О3.4` | РПО `О3.1–О3.4`)

- **Ключові результати**: непрозорі токени `wbt_...` (SHA-256 хеш у PostgreSQL, паролі `PBKDF2-SHA256`) працюють між `app-a` і `app-b` та миттєво відкликаються при `logout`; браузерний клієнт зберігає активний токен у `sessionStorage` (ізольовано в межах вкладки, очищується при закритті та `logout`, не записується в `localStorage` або URL); заголовок `X-User-Id` ігнорується; чужі та відсутні об'єкти повертають однаковий `404`; 7-кроковий сценарій клієнта `runWebLab3Scenario()` проходить `7/7` перевірок із явним CORS (`http://localhost:3000`); у Ray при `IN_FLIGHT_LIMIT=2` на 6 задачах `max_in_flight_observed = 2`, а збій `after_effect_before_ack` завершується з `delivery_count = 2` та `roster_count = 1`.

| Пункт | Де реалізовано | Як перевірити |
| :--- | :--- | :--- |
| **Web О3.1–О3.4** | `Services/WebAuthService.cs`, `Endpoints/AuthEndpoints.cs`, `GroupEndpoints.cs`, `Program.cs`, `client/api.js` | `dotnet test --filter WebLab3` та кнопка сценарію Web ЛР3 на `http://localhost:3000` (або розділ 13 `verify_all.ps1`) |
| **РПО О3.1–О3.4** | `ray_worker/app.py`, `Services/Processing/RayTaskClient.cs`, `RayEffectReceiverService.cs`, `EnrollmentWorkerPool.cs` | `dotnet test --filter DpcLab3` та розділ 14 `scripts/verify_all.ps1` (`IN_FLIGHT_LIMIT=2`, `faults/after_effect_before_ack`) |

### 6.4 Лабораторна робота №4 (Web `О4.1–О4.5` | РПО `О4.1–О4.5`)

- **Ключові результати**: контур `Outbox -> Kafka (domain-events) -> worker -> external-sim` коректно витримує `503 Retry-After`, падіння `publisher_before_send` і `after_external_before_commit` (`effects = 1`, `decanate_roster = 1`, `notifications = 1`, `diffs = 0`); на датасеті `main` (`2 000 000` рядків, `DISC-001 = 40%`) `salting` (`salt_buckets=8`) зменшив перекіс записів у стадії join з `11.75x` (`895 240` max) до `1.80x` (`223 625` max) при повному збігу з PyArrow-еталоном (`diffs = 0`); зупинка `spark-worker-1` під час активної стадії зафіксувала `ExecutorLostFailure` і завершилась перерахунком на вцілілому воркері з `diffs = 0`.

| Пункт | Де реалізовано | Як перевірити |
| :--- | :--- | :--- |
| **Web О4.1–О4.5** | `Services/RegistrationOperationService.cs`, `OutboxPublisherService.cs`, `KafkaRegistrationWorkerService.cs`, `external-sim/app.py`, `client/api.js` | `dotnet test --filter WebLab4`, кнопка сценарію Web ЛР4 на `:3000` та розділ 15 `scripts/verify_all.ps1` |
| **РПО О4.1–О4.5** | `tools/generate_parquet.py`, `tools/spark_stages.py`, `spark/jobs/report.py`, `spark/reference_calc.py`, `Services/SparkReportService.cs` | `dotnet test --filter DpcLab4` та розділ 16 `scripts/verify_all.ps1` (`control`/`main`, `baseline` vs `salting`, kill `spark-worker-1`) |

---

## 7. Досліди

| Дослід | Режим і команда | Дані та параметри | Що видно у результаті |
| :--- | :--- | :--- | :--- |
| **Гонка на ресурсі (РПО О1.4)** | `ALLOW_TEST_OVERRIDES=true`; `POST /v1/admin/reset?unsafeMode=true\|false` (розділ 5 `verify_all.ps1`) | `DISC-TEST-SAFE` (`5` місць), `20` одночасних клієнтів | `UNSAFE`: `taken = 7..11 > 5` (`invariant_holds=false`); `SAFE` (`FOR UPDATE`): рівно `5 done`, `15 rejected` |
| **Закон Літтла та `SIGTERM` (РПО Д1.2, Д1.4)** | Кнопка Д1.2 у клієнті `:3000` або розділи 6, 9 `scripts/verify_all.ps1`; `docker compose stop app-a` при заповненій черзі | Потік `~4 зап./с` (50 с після 10 с розігріву); повна черга `QUEUE_CAPACITY=100` (`103` прийнятих + `429`) + `SIGTERM` | Розбіжність $L$ та $\lambda W \le 1.3\%$; під час зупинки нові запити отримують `503`, `103/103` дренуються за ~`16 с`, `GET` лишається `200` через `app-b` |
| **Конкурентний штурм (Web О2.1)** | Розділ 11.1 `scripts/verify_all.ps1` (`app-a :8001` + `app-b :8002`) | `500` студентів, група `WEB-CONC-25` (`25` місць) | Рівно `25 × 201 Created` і `475 × 409 Conflict` за `0.76 с`, жодного перевищення квоти |
| **Масштабування та спільна сума (РПО О2.3–О2.4)** | `pwsh scripts/measure_compute.ps1` (`POST /v1/compute`) | `[0, 60]`, $n = 2.5\cdot 10^8$ (`workers=1,2,4`, `naive` vs `composite`); $n = 10^7$ (`none`/`lock`/`local`) | $S_{\text{med}}(4)=2.960$, `composite` швидший у `2.14x`; `mode=none` втрачає `~68%` суми, `lock` у `8.3x` повільніший за `local` |
| **Обмеження `IN_FLIGHT_LIMIT` і збій Ray (РПО О3.2, О3.4)** | Розділ 14 `scripts/verify_all.ps1` (`IN_FLIGHT_LIMIT=2`, `FAULTS=on`) | Пакет `6` заявок (`slow=250..300` мс); прапорець `faults/after_effect_before_ack` | `max_in_flight_observed = 2` (надлишок чекає в черзі ЛР1); після падіння воркера `delivery_count = 2`, `roster_count = 1` |
| **Надійність Outbox/Kafka (Web О4.4)** | Розділ 15.2 `scripts/verify_all.ps1` (`FAULTS=on`, `/admin/unavailable?seconds=3`) | Прапорці `publisher_before_send`, `after_external_before_commit`, `503` симулятора | Подія не губиться і не дублює побічний ефект у `external-sim` (`effects = 1`) та `decanate_roster` (`1` рядок) |
| **Перекіс ключів і відмова Spark (РПО О4.4–О4.5)** | Розділ 16 `scripts/verify_all.ps1` (`POST /v1/reports/main/refresh`, `/tools/spark_stages.py`) | `main` (`2 000 000` рядків, `40%` `DISC-001`), `partitions=16`, `salt_buckets=8` + `kill spark-worker-1` | Перекіс записів у Stage 4 падає з `11.75x` до `1.80x`; при втраті `spark-worker-1` звіт завершується з `diffs = 0` |

---

## 8. Межі гарантій і керовані відмови

У навчальному стенді ін'єкція відмов увімкнена за замовчуванням (`FAULTS=on`; за потреби вимикається через `FAULTS=off`). Прапорці у спільному каталозі `/faults/*` атомарно переміщуються й видаляються при першому спрацюванні з однорядковим JSON-логом `"event":"fault.hit"` (із полями `place` та `fault`), а контейнери `app-a`, `app-b`, `publisher`, `worker`, `ray-worker`, `ray-worker-2` мають політику `restart: unless-stopped`:

1. **`after_commit_before_response` (Web О2.3)**:
   - *Місце, команда та журнал*: `FaultInjector.MaybeTriggerAfterCommitBeforeResponse` (у `app-a`/`app-b` після `COMMIT`, до HTTP-відповіді); увімкнення `docker compose exec -T app-a touch /faults/after_commit_before_response`; у логах `docker compose logs app-a app-b` — `"event":"fault.hit", "place":"after_commit_before_response", "fault":"after_commit_before_response"` і завершення процесу `exit 137` (`nginx` не повторює `POST` автоматично).
   - *Що показав дослід*: аварійне падіння `app-a` компенсується повторним запитом клієнта з тим самим `Idempotency-Key` через `app-b`, який повертає збережений `201 Created` без створення другого запису.
   - *Яких відмов НЕ охоплює*: втрату постійного диска PostgreSQL; повторний запит клієнта з новим `Idempotency-Key` або після спливу `IDEMPOTENCY_KEY_TTL_MINUTES` (24 год); повну недоступність обох примірників API довше за бюджет очікування клієнта (`8 с`, у такому разі клієнт чесно повідомляє «Результат невідомий»).
2. **`publisher_before_send`, `after_external_before_commit` та `503` (Web О4.4)**:
   - *Місце, команда та журнал*: `OutboxPublisherService` (перед відправкою в Kafka) і `KafkaRegistrationWorkerService` (після відповіді `external-sim`, до `COMMIT`); увімкнення `Set-Content faults/publisher_before_send "1"`, `Set-Content faults/after_external_before_commit "1"` та `Invoke-RestMethod -Method Post "http://127.0.0.1:8090/admin/unavailable?seconds=3"`; у логах `publisher`/`worker` — `"event":"fault.hit"` (`exit 137`) та `"event":"external_sim_temporary_unavailable"`.
   - *Що показав дослід*: Transactional Outbox гарантує доставку `at-least-once` у Kafka після рестарту `publisher`, а комбінація ідемпотентного ключа `operation_id` у виклику `external-sim` і таблиці `processed_messages(handler_id, event_id)` у транзакції БД забезпечує відсутність подвійного запису у відомість та стійкість до тимчасових `503`.
   - *Яких відмов НЕ охоплює*: зовнішній сервіс, який ігнорує `Idempotency-Key` і не є ідемпотентним; нескінченно «отруєні» (невалідні за схемою) повідомлення у брокері без окремої черги DLQ (`Д4.4` поза обсягом); повну втрату томів Kafka до читання консюмером за одночасного очищення `outbox_events`.
3. **`after_effect_before_ack` та втрата виконавця у кластері Ray (РПО О3.1, О3.4)**:
   - *Місце, команда та журнал*: `ray_worker/app.py` (після відповіді приймача `/v1/internal/ray-effect-receiver`, до ack задачі); увімкнення `docker compose exec -T ray-worker touch /faults/after_effect_before_ack`; у логах `ray-head`/`ray-worker`/`ray-worker-2` — `"event":"fault.hit", "place":"after_effect_before_ack", "fault":"after_effect_before_ack"` та `exit 137` процесу воркера. Зупинка одного виконавця (`docker compose stop ray-worker`) компенсується другим незалежним вузлом `ray-worker-2`.
   - *Що показав дослід*: Ray перезапускає задачу, а таблиця `dpc_applied_effects` за ключем `request_id` запобігає повторній зміні місць і дублюванню рядка в `decanate_roster`.
   - *Яких відмов НЕ охоплює*: одночасну відмову головного координатора `ray-head` (SPOF кластера Ray без HA-GCS); вичерпання ліміту `RAY_TASK_MAX_RETRIES` при тривалому падінні всіх `ray-worker`.
4. **Примусова зупинка `spark-worker-1` та `salting` (РПО О4.4–О4.5)**:
   - *Місце, команда та журнал*: один із двох виконавців Spark Standalone під час активної стадії звіту; увімкнення `docker compose kill spark-worker-1`; у event-лозі Spark — `SparkListenerExecutorRemoved` і `ExecutorLostFailure`; відновлення: `docker compose up -d spark-worker-1`.
   - *Що показав дослід*: Spark Standalone перераховує втрачені партиції на вцілілому `spark-worker-2` без розбіжностей із еталоном (`diffs = 0`), а `salting` усуває перекіс shuffle-читання на гарячому ключі.
   - *Яких відмов НЕ охоплює*: загибель драйвера `spark-submit` (`spark-runner`) або `spark-master` під час розрахунку (потребує повторного виклику `/refresh`); одночасну втрату всіх виконавців понад `spark.task.maxFailures = 4`; крім того, на легких агрегаціях (`count`) двоступеневий `salting` додає невеликі накладні витрати на другий shuffle-етап.

---

## 9. Внесок учасників, бібліотеки та декларація про ШІ

- **Авторський внесок**: проєкт виконано індивідуально студентом **Зінківським Т. Є.** (група ІТІНФ-23-2) — схема БД та міграції `001`–`015`, контракт OpenAPI 3.1, серверне ядро `.NET 8` (Web + РПО + Outbox `publisher` + Kafka `worker` + процеси обчислень), інтеграція Ray і Spark, автономний клієнт JS ES6+, 239 автотестів xUnit і скрипти верифікації.
- **Основні бібліотеки**: `.NET 8 / ASP.NET Core Minimal API`, `Npgsql 8.0.3` (без ORM), `Confluent.Kafka 2.6.1` + `Apache Kafka 3.9.0`, `PostgreSQL 16`, `Nginx 1.27`, `Ray 2.38.0` + `FastAPI` + `httpx`, `PySpark 3.5.5` + `PyArrow 19.0.1`, `xUnit 2.8.1`, `@stoplight/spectral-cli 6.11.1`.
- **Декларація про використання ШІ**: мовні моделі використовувалися як допоміжний засіб під час структурування коду, тестів та документації; усі SQL-транзакції, механізми конкурентності й результати експериментів перевірено автором та підтверджено автотестами.
