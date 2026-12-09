# Об'єднаний навчальний проєкт С10: «Запис на вибіркові дисципліни»

**Лабораторні роботи №1–6: Web + РПО** — єдина платформа запису студентів на навчальні групи вибіркових дисциплін, формування відомості деканату, потокової аналітики та відмовостійкої координації (`.NET 8`, `PostgreSQL 16`, `Nginx`, `Kafka 3.9 KRaft`, `Python Ray 2.38`, `Apache Spark 3.5.5`, `etcd v3.5.18`, `Docker Compose`, `JavaScript ES6+`).

---

## 1. Огляд проєкту С10

- **Курси та обсяг**:
  - **«Обмін даними у Web-застосунках»**: основні пункти **ЛР1–ЛР6** (`О1.1–О1.7`, `О2.1–О2.4`, `О3.1–О3.4`, `О4.1–О4.5`, `О5.1–О5.4`, `О6.1–О6.4`) і додаткові **ЛР1** (`Д1.1–Д1.5`).
  - **«Розподілені та паралельні обчислення» (РПО)**: основні пункти **ЛР1–ЛР6** (`О1.1–О1.5`, `О2.1–О2.4`, `О3.1–О3.4`, `О4.1–О4.5`, `О5.1–О5.5`, `О6.1–О6.3`) і додаткові **ЛР1** (`Д1.1–Д1.4`).
  - *Додаткові пункти **Д2.x–Д6.x** обох курсів не реалізовувалися.*
- **Головний інваріант С10**: бронювання вільного місця у `discipline_group` (`available >= 0`, $\text{taken} \le \text{seats}$), ліміти $K = 5$ дисциплін і $30.0$ ЄКТС, часове вікно `[opens_at, closes_at)` (`Europe/Kyiv`) та заборона подвійного запису на одну дисципліну і подвійного списання місця між Web та РПО.
- **Структура репозиторію**:
  - `src/EnrollmentService/` — Minimal API (`.NET 8`, `Npgsql` без ORM): `Domain/`, `Contracts/`, `Infrastructure/`, `Endpoints/`, `Http/`, `Queues/`, `Metrics/`, `Services/{Enrollment,Coordination,Registration,Compute,Processing}/`, `Repositories/`.
  - `migrations/` — версіоновані SQL-міграції `001`–`018` з перевіркою SHA-256 контрольних сум при старті.
  - `gateway-a` / `gateway-b`, `publisher`, `worker`, `external-sim/`, `ray_worker/`, `spark/`, `coordinator/`, `etcd`, `tools/` — розширений стек сервісів Docker Compose (21 сервіс).
  - `client/` — окремий браузерний клієнт поза Docker (`index.html`, `styles.css`, `api.js`, `modules/*.js`, `serve.mjs`).
  - `tests/` — автотести xUnit (`EnrollmentService.Tests`) і модульні JS-тести (`tests/client/notifications.test.mjs`).
  - `scripts/` — оркестратор `verify_all.ps1` (`scripts/verification/*.ps1`) і скрипти вимірювань; `docs/` — детальний технічний додаток і фікстури.

---

## 2. Швидкий старт

**Передумови**: `Docker Engine >= 24.0`, `Docker Compose v2 >= 2.20`, `.NET SDK >= 8.0`, `Node.js >= 20.0`, `Python 3`, `PowerShell (pwsh) >= 7.4`; мінімум `4 CPU` та `6 ГБ` ОЗУ (`8+ ГБ` рекомендовано).

```powershell
# 1. Скопіюйте конфігурацію оточення (локальний .env не відстежується в Git)
cp .env.example .env

# 2. Запустіть увесь стек (21 сервіс: міграції 001–018 і топіки Kafka створюються автоматично)
docker compose up -d --build

# 3. За потреби згенеруйте набори Parquet для пакетних звітів Spark (control і main 2M)
docker compose exec spark-runner python /tools/generate_parquet.py --preset control --out /data/datasets/control
docker compose exec spark-runner python /tools/generate_parquet.py --preset main --rows 2000000 --hot-share 0.4 --seed 42 --parts 16 --out /data/datasets/main

# 4. Запустіть браузерний клієнт (http://localhost:3000 -> Nginx http://localhost:8080)
node client/serve.mjs
```

- **Основні порти**: `:3000` (UI), `:8080` / `:8000` (Nginx Web/РПО), `:8001`/`:8002` (`app-a`/`app-b`), `:8091`/`:8092` (`gateway-a`/`gateway-b`), `:8090` (`external-sim`), `:8095` (`spark-runner`), `:8266` (`ray-head`), `:8280` (`spark-master`), `:4040`/`:4041` (Spark UI/Stream UI), `:9094` (Kafka), `:2379` (`etcd`).
- **Демо-облікові записи** (налаштовуються через [.env.example](.env.example)): студенти `student-1`..`student-3`, `student-lr5-*`, `student-lr6-*` (`role=user`, пароль за замовчуванням `StudentPass2026!`); персонал `staff-1`, `deanery` (`role=staff`, `StaffPass2026!`); токен РПО (`API_AUTH_TOKEN` / `API_TOKEN`): `secret-c10-token-2026`.

---

## 3. Матриця реалізованих пунктів ЛР1–ЛР6

| ЛР | Курс «Web» (ключові механізми) | Курс «РПО» (ключові механізми) |
| :---: | :--- | :--- |
| **ЛР1** | `О1.1–О1.7`, `Д1.1–Д1.5`: життєвий цикл `held -> confirmed/expired/cancelled`, курсори, `Europe/Kyiv` DST, `NUMERIC(3,1)`, RFC 9457, `traceparent`, `least_conn` | `О1.1–О1.5`, `Д1.1–Д1.4`: обмежена черга (`QUEUE_CAPACITY=100`, `429`), `p95 /health <= 100 мс`, `Monitor`/`Channel`, `async`/`threads`, закон Літтла, `SIGTERM -> 503` + резервний `GET` (`app-b`) |
| **ЛР2** | `О2.1–О2.4`: песимістичне блокування `FOR UPDATE` (`student -> discipline_group`), збережена HTTP-ідемпотентність, збій `after_commit_before_response` і клієнтські ретраї з backoff | `О2.1–О2.4`: паралельне чисельне інтегрування $\lambda(t)$ у процесах ОС (`POST /v1/compute`), аналітичний еталон (`O(h^2)`), профілювання `dotnet-trace`, порівняння `none`/`lock`/`local` |
| **ЛР3** | `О3.1–О3.4`: непрозорі токени `wbt_...` з відкликанням при `logout`, ізоляція `404`, `PATCH / If-Match`, `staff` RBAC, явний CORS, сценарій `runWebLab3Scenario()` | `О3.1–О3.4`: кластер Ray (`ray-head` + `ray-worker` + `ray-worker-2`), `IN_FLIGHT_LIMIT`, ідемпотентний ефект `dpc_applied_effects`, збій `after_effect_before_ack` |
| **ЛР4** | `О4.1–О4.5`: операції `202` + `Retry-After`, Transactional Outbox -> Kafka (`domain-events`) -> `worker` -> `external-sim`, стійкість до `503`/збоїв, UI-сценарій ЛР4 | `О4.1–О4.5`: Parquet зі skew (`control`/`main`), Spark SQL (`baseline` vs `salting`), PyArrow-еталон (`diffs=0`), відмовостійкість при `kill spark-worker-1` |
| **ЛР5** | `О5.1–О5.4`: 30с одноразові квитки `/v1/ws-tickets`, два WS-шлюзи (`gateway-a`/`gateway-b`) на Kafka `notifications`, logout `1008`, безпропускна стрічка `/v1/me/notifications*` і тригер `018` | `О5.1–О5.5`: Spark Structured Streaming по `enrollments`, дедуплікація, ковзні вікна `60s/10s`, `watermark` `30s` vs `60s`, збій `stream_after_db_commit_before_checkpoint`, звірка з `/v1/panel/batch` |
| **ЛР6** | `О6.1–О6.4`: прапорець `SECOND_CHOICE_ENABLED`, expand-міграції, сумісність `v1-lr4` + події `v1`, `/ready`, zero-downtime `tools/rolling-update.ps1` (`0%` помилок, WS `1012`) | `О6.1–О6.3`: координатори в `etcd v3.5.18` (`TTL=5s`, `/v3/kv/txn`), захист поколінням (`409 stale_generation`), `/v1/history/check`, ізольований дослід `FENCING=on/off` |

---

## 4. Сумісність версій v1/v2 і безпечний відкат (Web О6.1–О6.2)

- **Керування випуском**: прапорець `SECOND_CHOICE_ENABLED` (`true` за замовчуванням) вмикає `/v1/second-choices`; при `false` нові запити другого вибору повертають `409 second_choice_disabled`, а базові маршрути `v1` продовжують роботу. Порядок розгортання — **expand -> migrate -> enable**: спершу застосовуються міграції `016–018`, потім оновлюються `worker`/`publisher`, далі почергово `app-a`/`app-b` через `/ready` і `gateway-a`/`gateway-b`.

| Напрямок перевірки | Версія `v1` (`v1-lr4`) | Версія `v2` (поточна) | Фактичний результат |
| :--- | :---: | :---: | :--- |
| HTTP-клієнт `v1` (`docs/client-v1.json`) -> сервер `v2` | Сумісний | **Так** | Перевірено проти `v2` та з `c10-enrollment:v1-lr4` поверх розширеної схеми: `[200, 200, 201, 201, 200, 200, 200]` |
| Подія Kafka `v1` (`docs/fixtures/v1-registration-requested.json`) -> `worker v2` | Сумісний | **Так** | Реальний тест `ProcessMessageAsync` і живий прогін через Kafka `domain-events` -> `confirmed`, `decanate_roster=1`, `registration.succeeded` |
| Вставка сповіщень `v1` (без `position`) поверх тригера `018` | Сумісний | **Так** | Тригер `fn_assign_notification_position()` безпечно призначає послідовні `position` без пропусків |

```powershell
# Побудова базового образу v1-lr4 з точного коміту до ЛР5–ЛР6 (без зміни робочого дерева):
git worktree add ../c10-v1-lr4 4312906de6584996d8390f104a46f511310c5ffb
docker build -t c10-enrollment:v1-lr4 -f ../c10-v1-lr4/Dockerfile ../c10-v1-lr4
git worktree remove ../c10-v1-lr4

# Безпечний відкат застосунку без втрати таблиць second_choice_intents і даних БД:
# 1) Негайне вимкнення функції другого вибору прапорцем:
$env:SECOND_CHOICE_ENABLED = "false"
docker compose up -d --no-deps app-a app-b
Remove-Item Env:SECOND_CHOICE_ENABLED -ErrorAction SilentlyContinue

# 2) Або почергове повернення попередніх образів v1-lr4 поверх розширеної схеми 016–018:
$env:APP_TAG = "v1-lr4"
pwsh -NoProfile -ExecutionPolicy Bypass -File tools/rolling-update.ps1 -SkipBuild app-a app-b
Remove-Item Env:APP_TAG -ErrorAction SilentlyContinue
```

---

## 5. Верифікація та тестування

```powershell
# Контракт OpenAPI 3.1 (Spectral), xUnit та JS-тести клієнта
npx --yes @stoplight/spectral-cli lint openapi.yaml --fail-severity=warn
dotnet test tests/EnrollmentService.Tests/EnrollmentService.Tests.csproj
node --test tests/client/notifications.test.mjs

# Повна модульна верифікація ЛР1–ЛР6 (недеструктивна щодо основного потоку Spark)
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/verify_all.ps1

# Окремі деструктивні перевірки Web О6.4 (відтворено за 12.203 с, 4 192/4 194, помилок 0.0477%) та РПО О6.3:
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/verify_rolling_update.ps1
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/verify_fencing.ps1
# Або запуск verify_all разом із деструктивними тестами ЛР6:
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/verify_all.ps1 -IncludeLab6Disruptive

# Запуск скрізного автотесту викладача за checks.yaml (тимчасово SIM_REJECT_SHARE=0, зберігаючи 10% за замовчуванням):
$env:SIM_REJECT_SHARE = "0"
docker compose up -d --no-deps external-sim
# ... виконати перевірку за checks.yaml, після чого повернути штатні 10% імітованих відмов (0.10):
Remove-Item Env:SIM_REJECT_SHARE -ErrorAction SilentlyContinue
docker compose up -d --no-deps external-sim
```

---

## 6. Документація та контракти

- Технічний додаток (діаграми, змінні, межі відмов і таблиці дослідів ЛР1–ЛР6): [docs/architecture-and-experiments.md](docs/architecture-and-experiments.md)
- Компактна матриця трасування (`пункт методички -> файл реалізації -> команда перевірки`): [docs/architecture-and-experiments.md (розділ 9)](docs/architecture-and-experiments.md#9-матриця-трасування-вимог-пункт-методички---реалізація---перевірка)
- Контракт OpenAPI 3.1: [openapi.yaml](openapi.yaml)
- Автоматизована конфігурація перевірок: [checks.yaml](checks.yaml)
- Зразок конфігурації середовища: [.env.example](.env.example)
- Артефакти зворотної сумісності: [docs/client-v1.json](docs/client-v1.json), [docs/fixtures/v1-registration-requested.json](docs/fixtures/v1-registration-requested.json)

---

## 7. Автори та декларація використання ШІ

- **Виконавець**: **Зінківський Тимур Євгенійович**, група **ІТІНФ-23-2** (індивідуальне виконання теми С10 за курсами «Обмін даними у Web-застосунках» та «Розподілені та паралельні обчислення»).
- **Стек і ліцензовані компоненти**: `.NET 8`, `Npgsql 8.0.3`, `PostgreSQL 16`, `Confluent.Kafka 2.6.1`, `Apache Kafka 3.9.0`, `Nginx 1.27`, `etcd v3.5.18`, `Ray 2.38.0`, `PySpark 3.5.5`, `PyArrow 19.0.1`, `xUnit 2.8.1`, `@stoplight/spectral-cli`.
- **Декларація щодо ШІ**: мовні моделі використовувалися як допоміжний інструмент при рефакторингу та структуруванні тестів і документації; усі SQL-транзакції, механізми конкурентності, потокової обробки й експериментальні заміри перевірені автором на живому стенді.
