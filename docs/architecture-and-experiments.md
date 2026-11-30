# Детальна архітектура, механізми надійності та протоколи дослідів (C10, ЛР1–ЛР4)

Цей документ є технічним додатком до основного [README.md](../README.md) і містить розгорнуті схеми, опис внутрішніх механізмів синхронізації, діаграми станів та повні експериментальні таблиці за лабораторними роботами №1–4.

---

## 1. Модель предметної області С10 та діаграми станів

- **Спільний ресурс та головний інваріант**: таблиця `discipline_group` і представлення `VIEW group_seats` (`taken = GREATEST(seats - available, roster_count)`). Інваріант системи: $\text{taken} \le \text{seats}$ і $\text{available} \ge 0$ без перевищення квоти навіть за конкурентних запитів та повторного доставлення задач.
- **Математичний еталон РПО ЛР2**: інтенсивність заявок $\lambda(t) = B + A e^{-t/\tau}$ ($A=50$, $B=5$, $\tau=10$, $T=60$) з аналітичною первісною $F(t) = B t - A\tau e^{-t/\tau}$ і точним значенням $I_{\text{ref}}(0,60) = 798.7606239117$.

### 1.1 Життєвий цикл Web-запису (`enrollment`, О1.1 Web)

```mermaid
stateDiagram-v2
    [*] --> held: POST /v1/enrollments (expires_at = now + 15 хв)
    held --> confirmed: Запис у decanate_roster через РПО (POST /registrations) або POST /confirm після фіксації
    held --> cancelled: POST /cancel (місце повертається у групу)
    held --> expired: Фонове/ліниве прострочення після expires_at
    confirmed --> [*]
    cancelled --> [*]
    expired --> [*]
```

| Початковий стан | Подія (HTTP-запит) | Кінцевий стан | Версія | Вплив на `available` і ліміти |
| :--- | :--- | :--- | :--- | :--- |
| *(новий)* | `POST /v1/enrollments` | `held` | `v = 1` | `available - 1`, `active_count + 1`, `active_ects + ects` |
| `held` (у відомості `decanate_roster`) | `POST /v1/enrollments/{id}/confirm` | `confirmed` | `v + 1` | Без змін; без запису в `decanate_roster` повертає `409 roster_registration_required` |
| `held` | `POST /v1/enrollments/{id}/registrations` | `confirmed` | `v + 1` | Без змін; РПО створює запис у `decanate_roster` і сповіщає Web |
| `held` (непросрочений, відсутній у `decanate_roster`) | `PATCH /v1/enrollments/{id}` (`If-Match`) | `held` | `v + 1` | Переносить бронь у нову групу, перевіряє ліміти та коригує `active_ects`; за наявності в `decanate_roster` синхронізує `confirmed` і повертає `409`; при спливі `expires_at` переводить у `expired` і повертає `409` |
| `held` | `POST /v1/enrollments/{id}/cancel` | `cancelled` | `v + 1` | `available + 1`, `active_count - 1`, `active_ects - ects` |
| `held` ($t > \text{expires\_at}$) | Таймер (2 с) / звернення | `expired` | `v + 1` | `available + 1`, `active_count - 1`, `active_ects - ects` |
| `confirmed` | `POST /confirm` | `confirmed` | Без змін | Ідемпотентно `200 OK` |
| `confirmed` | `POST /cancel`, `PATCH` або `/registrations` | `confirmed` | Без змін | Відмова `409 Conflict` |

### 1.2 Життєвий цикл заявки РПО (`enrollment_requests`, О1.1 РПО)

```mermaid
stateDiagram-v2
    [*] --> queued: POST /v1/enrollment-requests або /registrations (202 Accepted)
    queued --> processing: Воркер вилучив заявку (started_at)
    processing --> done: Приймач ефекту зафіксував decanate_roster + dpc_applied_effects
    processing --> rejected: Предметна відмова (місць немає, ліміти K / 30.0 ЄКТС, закрита група)
    processing --> failed: Невідновлювана помилка без зафіксованого ефекту в dpc_applied_effects
```

### 1.3 Розмежування Web та РПО і надійна узгодженість (§1.10)

1. **Автономний стенд РПО (`POST /v1/enrollment-requests`)**: доступний лише для груп із `dpc_sandbox_enabled = true` (`DISC-DPC-01`, `DISC-TEST-SAFE`). Інші групи повертають `422 dpc_sandbox_disabled`.
2. **Спільна наскрізна реєстрація (`POST /v1/enrollments/{id}/registrations`)**:
   - Web-контур створює `held` (резервує місце і ліміти), після чого заявка передається у чергу РПО.
   - Воркер РПО не змінює напряму таблицю `enrollment` і **не виконує повторного декременту `available`**.
   - Після коміту у `decanate_roster` і `dpc_applied_effects` викликається `IWebEnrollmentNotifier.NotifyRosterRecordedAsync` (до 3 спроб з експоненційним відступом 50 мс і 100 мс), а фонова служба `HeldEnrollmentExpirationBackgroundService` кожні 2 с звіряє `held`-записи з `decanate_roster` (з фільтром `dr.created_at < NOW() - INTERVAL '2 seconds'` для усунення перегонів із миттєвими перевірками).
   - `ExpireStaleHeldEnrollmentsAsync` виключає будь-які `enrollment`, що вже присутні у `decanate_roster`.
   - `HasActiveEnrollmentForDisciplineAsync` виконує `UNION ALL` по таблицях `enrollment` (`held`, `confirmed`) та `decanate_roster`.

---

## 2. Схема бази даних, міграції та цілісність

```mermaid
erDiagram
    discipline ||--o{ discipline_group : "має групи"
    student ||--o{ enrollment : "створює"
    student ||--o| web_users : "синхронізований тригером"
    web_users ||--o{ web_auth_tokens : "має токени"
    discipline_group ||--o{ enrollment : "резервує"
    enrollment_requests ||--o| decanate_roster : "результат"
    enrollment_requests ||--o| dpc_applied_effects : "ідемпотентний ефект"
```

- **Контрольована денормалізація і композитні FK (`005_composite_foreign_keys.sql`)**: атрибут `discipline_id` дублюється в `enrollment` та `decanate_roster` для часткового індексу `idx_enrollment_active_student_discipline(student_id, discipline_id) WHERE status IN ('held', 'confirmed')` і захищається складеним `FOREIGN KEY (group_id, discipline_id) REFERENCES discipline_group(id, discipline_id)`.
- **Незмінність міграцій**: `DatabaseInitializer` звіряє SHA-256 кожного SQL-файлу (`001`–`014`) із таблицею `schema_migrations`. Проблема індексу `003` vs `004` виправлена за правилом roll-forward у `006_global_unique_idempotency_key.sql`.
- **Масштабований тестовий пул Web О2.1 (`013_web_o21_500_students.sql`)**: додає 500 ізольованих студентів `student-web-o21-001`..`student-web-o21-500` (із синхронізацією у `web_users` тригером `trg_sync_student_to_web_users` з міграції `012`) без модифікації наявної міграції `011`.
- **Точні величини та час**: ЄКТС зберігаються у `NUMERIC(3,1)` і обчислюються через `decimal`; часові мітки у `TIMESTAMPTZ` (UTC); часове вікно вибору $[opens\_at, closes\_at)$ перевіряється чистою функцією `EnrollmentDomainRules.IsWithinEnrollmentWindow` з урахуванням `Europe/Kyiv`.

---

## 3. Внутрішні механізми контуру Web (ЛР1–ЛР3)

### 3.1 Конкурентність і блокування (`POST /v1/enrollments`, О2.1)
1. Транзакційний advisory-замок за ключем ідемпотентності: `pg_try_advisory_xact_lock(202610, hashtext(@idempotencyKey))` (повертає `409 idempotency_key_in_progress` для одночасного дублю).
2. Блокування рядків у канонічному порядку `student -> discipline_group` (`FOR UPDATE`), що виключає взаємні блокування (deadlocks) між `app-a` та `app-b`.
3. Умовний декремент `UPDATE discipline_group SET available = available - 1 WHERE id = @groupId AND available > 0`.

### 3.2 Ідемпотентність Web О2.2 та керований збій О2.3–О2.4
- Міграція `011_web_idempotency_lr2.sql` зберігає `idempotency_operation`, `idempotency_key` (глобально унікальний індекс), канонічний SHA-256 відбиток `request_payload_hash` (`ComputeWebEnrollmentFingerprint`), `idempotency_state`, початкову відповідь (`201`, JSON-тіло, `Location`) та `idempotency_expires_at`.
- За відсутності `Idempotency-Key` — `400 missing_idempotency_key`; за іншого тіла/користувача з тим самим ключем — `422 idempotency_key_payload_mismatch`.
- Фонове очищення `CleanupExpiredIdempotencyKeysBatchAsync` очищує лише прострочені метадані пачками по 100 записів (`FOR UPDATE SKIP LOCKED`) без видалення `enrollment`.
- **Fault O2.3 (`FaultInjector.cs`)**: при `FAULTS=on` і наявності `/faults/after_commit_before_response` прапорець атомарно переміщується/видаляється після `tx.CommitAsync()`, логується `fault.hit`, і процес завершується з кодом `137` до надсилання HTTP-відповіді.
- **Повтори клієнта О2.4 (`client/api.js`)**: один `Idempotency-Key` на операцію, `maxAttempts = 4`, `attemptTimeoutMs = 3500`, `totalBudgetMs = 8000` через `AbortController` (включаючи читання тіла відповіді), експоненційний відступ із джитером і дотриманням $\text{delay} \ge \text{Retry-After}$; постійні помилки (`400`, `401`, `403`, `404`, `422`, предметні `409`) не повторюються; при вичерпанні бюджету виводиться **«Результат невідомий»**.

### 3.3 Серверна автентифікація, об'єктний доступ, захист `PATCH` і CORS (Web ЛР3: О3.1–О3.4)
- **Непрозорі токени (О3.1)**: таблиці `web_users` (`PBKDF2-SHA256`, 100 000 ітерацій з сіллю) та `web_auth_tokens` (SHA-256 хеш токена `wbt_...`, `expires_at`, `revoked_at`). Перевіряються у `RequestIdentityMiddleware` для обох вузлів `app-a` і `app-b`. Заголовок `X-User-Id` повністю ігнорується. Службовий `API_AUTH_TOKEN` РПО та користувацькі Web-токени суворо ізольовані (`401` при перехресному використанні).
- **Доступ до об'єктів, RBAC і гонка `PATCH` (О3.2)**: списки `/v1/enrollments` та `/v1/students` фільтруються за поточним автентифікованим користувачем; читання/зміна/підтвердження/скасування чужого чи відсутнього `enrollmentId` однаково повертають `404`; `PATCH /v1/enrollments/{id}` перевіряє `If-Match` за наявності заголовка (`409` при конфлікті версії), всередині транзакції перевіряє відсутність запису в `decanate_roster` (інакше синхронізує `confirmed` і повертає `409 enrollment_already_confirmed`) та непросроченість строку `held` (`enrollment.Status == "expired"` або `expires_at < NOW()` повертають `409 enrollment_expired`); поля власника/статусу/версії в тілі заборонені (`422`); `POST /v1/groups/{id}/close` дозволено лише для `staff` (`403` для `user`, `401` без токена).
- **CORS і повторюваний сценарій клієнта (О3.3–О3.4)**: у `Program.cs` задано явний білий список `CORS_ALLOWED_ORIGINS` (`http://localhost:3000`, `http://127.0.0.1:3000`), методи `GET, POST, PATCH, OPTIONS` та дозволені заголовки; сторонній `Origin` не отримує `Access-Control-Allow-Origin` (і ніколи `*`). У `client/api.js` функція `runWebLab3Scenario()` загорнута в `try/catch/finally`, перевіряє фактичний HTTP-статус кожного із 7 кроків, попередньо підчищає старі `held`-записи у тестовій групі, у `finally` скасовує створене бронювання, відновлює сесію користувача та виводить успіх лише за умови проходження 7/7 перевірок.

---

## 4. Внутрішні механізми контуру РПО та Ray (ЛР1–ЛР3)

### 4.1 Обмежена черга, моделі виконання та Graceful Shutdown (О1.2, Д1.1, Д1.3, Д1.4)
- `MonitorRequestQueue` використовує `lock (_syncRoot)` + пасивне очікування без Busy-Waiting (`Monitor.Wait`/`Monitor.PulseAll` для `dedicated_threads` та `TaskCompletionSource` для `async_tasks`). Альтернатива `ChannelRequestQueue` — на `System.Threading.Channels`.
- `TryReserveSlot()` миттєво відсікає перевантаження черги (`QUEUE_CAPACITY = 100`) статусом `429 Too Many Requests` (`Retry-After: 1`) без навантаження БД, тоді як ідемпотентні повтори за `Idempotency-Key` обслуговуються з БД до резервування слота черги.
- При `SIGTERM` (`PosixSignalRegistration`) нові мутуючі запити отримують `503` із `X-Request-ID`, воркери та приймач `/v1/internal/ray-effect-receiver` завершують дренаж усіх прийнятих заявок (при перевищенні ємності пам'яті дозавантажуючи решту `queued` із PostgreSQL).

### 4.2 Часові мітки $t_1 \le t_2 \le t_3 \le t_4$ і закон Літтла (О1.5, Д1.2)
- Вимірювання здійснюються монотонним годинником `Stopwatch.GetTimestamp()` на кільцевій вибірці до 500 завершених заявок (`O(1)` пам'яті, `_trackedItems` обмежено до 2000 записів).
- $t_1$ — прийом `POST /v1/enrollment-requests`, $t_2$ — старт обробки (`started_at`), $t_3$ — коміт рішення (`finished_at`), $t_4$ — перше читання термінального стану клієнтом (`first_read_at`, атомарний `UPDATE` лише коли `status IN ('done','rejected','failed') AND first_read_at IS NULL`).
- При оцінці закону Літтла $L = \lambda \cdot W$ `MetricsCollector` обчислює точний часовий інтеграл $\frac{1}{T}\int Q(t)dt$ та незалежну 100 мс вибірку.

### 4.3 Бекенд `DPC_EXECUTION_BACKEND=local|ray`, Ray-кластер і відновлення (РПО ЛР3: О3.1–О3.4)
1. **Перемикач бекенду (`DPC_EXECUTION_BACKEND`, `ServiceOptions.cs`, `RayTaskClient.cs`)**:
   - Значення за замовчуванням: `ray` (диспетчеризація через `RAY_DISPATCHER_URL` у `ray-head`, при порожньому `RAY_DISPATCHER_URL` у xUnit-тестах автоматично працює локальний виконавець).
   - Значення `local`: `RayTaskClient.ExecuteAsync` явно спрямовує задачі у локальний in-process виконавець (`ExecuteInProcessWithRetryAsync`) із тією ж моделлю затримки, ретраїв та викликом `RayEffectReceiverService` (`worker_id = inproc:app-a`) без звернення до Ray-кластера; актуальне значення відображається в `GET /metrics` (`configuration.dpc_execution_backend`).
2. **Захищений диспетчер Ray (`ray_worker/app.py`)**:
   - Головний вузол `ray-head` запускається з `--num-cpus=0` (координатор кластера та FastAPI-диспетчер `/dispatch`), а окремий контейнер `ray-worker` виділяє `--num-cpus=4` для фактичного виконання `@ray.remote`-задач. Порт `8266` у `compose.yaml` публікується лише на `127.0.0.1:8266:8266`; контейнер `app-a` очікує `ray-head: service_healthy`.
   - `POST /dispatch` перевіряє `Authorization: Bearer <API_AUTH_TOKEN>` (`401`) та `X-Ray-Internal-Secret` (`403`) через `hmac.compare_digest`, обмежує параметри (`slow_min_ms`/`slow_max_ms <= 5000`, `max_retries <= 5`), а `execute_dpc_enrollment_task` використовує виключно конфігурацію `INTERNAL_RECEIVER_URL`, `API_AUTH_TOKEN` і `INTERNAL_RECEIVER_SECRET` зі змінних оточення Ray-контейнера.
3. **Обмежувач незавершених задач (`IN_FLIGHT_LIMIT`, О3.2)**:
   - В `EnrollmentWorkerPool` дозвіл на незавершену задачу (`WaitForInFlightSlotAsync`/`WaitForInFlightSlotBlocking`) під захистом `_dequeueGate` (`SemaphoreSlim(1, 1)`) береться **до** вилучення заявки з обмеженої черги. Звільнення слота виконується в `finally` одразу після завершення задачі незалежно від порядку фінішу.
4. **Атомарний приймач і дедуплікація (`RayEffectReceiverService`, О3.3)**:
   - Повільна перевірка (200–700 мс) виконується у віддаленому Ray-воркері (або в локальному виконавці при `DPC_EXECUTION_BACKEND=local`) поза транзакцією БД, після чого викликається приймач `RayEffectReceiverService`.
   - У межах однієї транзакції PostgreSQL під `pg_advisory_xact_lock(202633, hashtext(request_id))` приймач перевіряє `dpc_applied_effects`: якщо рішення вже зафіксовано, інкрементується `delivery_count` і повертається збережене рішення без повторної зміни `decanate_roster` чи `discipline_group.available`.
5. **Відмова після ефекту (`after_effect_before_ack`, О3.4) і захист від порчі статусу**:
   - За `FAULTS=on` і наявності файлу `/faults/after_effect_before_ack` Ray-воркер після отримання `200 OK` від приймача атомарно захоплює і видаляє прапорець, пише JSON-подію `fault.hit` і аварійно завершується (`os._exit(137)`). Ray автоматично виконує retry задачі, а приймач ідемптотентно повертає збережений ефект (`delivery_count >= 2`).
   - Якщо HTTP-відповідь диспетчера Ray втрачена після запису `done` або `rejected` у `dpc_applied_effects`, `EnrollmentRequestRepository.UpdateStatusAsync` блокує перезапис уже зафіксованих термінальних станів (`NOT IN ('done', 'rejected')` і `NOT EXISTS` у `dpc_applied_effects`), а `EnrollmentRequestProcessor` перед записом `failed` виконує звірку з `dpc_applied_effects` (`GetAppliedEffectDecisionAsync`), зберігаючи істинний статус `done` або `rejected`.

---

## 5. Повні експериментальні результати ЛР1–ЛР3

**Конфігурація вимірювального стенду**:
- **Процесор (CPU)**: `AMD Ryzen 7 5700X3D` — **8 фізичних ядер / 16 логічних процесорів**.
- **Хост-система**: Windows 11 Pro, `32 ГБ` DDR4, `.NET 8.0 Release`.
- **Ресурси Docker Desktop (WSL2)**: виділено `16` логічних CPU та `15.58 GiB` (`16 724 652 032` байт) ОЗУ; для контейнерів `app-a`, `app-b`, `postgres`, `nginx` жорсткі обмеження CPU/RAM не задано, `ray-head` запущено з `--num-cpus=0` та `shm_size=512mb`, `ray-worker` — з `--num-cpus=4` та `shm_size=512mb`.

### 5.1 Досліди ЛР1, емпірична вибірка N=500 та Web О2.1 на 500 студентах
- **О1.2 РПО (50 паралельних клієнтів, 8 с, `QUEUE_CAPACITY=100`, `WORKERS=3`)**: 155–160 відповідей `202`, ~8320–8365 `429 Retry-After: 1` без навантаження на БД, пікова черга `100/100`; затримка `/health` (Nginx): p50 = `1.05–1.30` мс, **p95 = `4.8–6.7` мс** ($\le 100$ мс); `/health-app-a`: **p95 = `2.0–2.7` мс**.
- **О1.4 РПО (SAFE vs UNSAFE на `DISC-TEST-SAFE`, 5 місць, 20 клієнтів)**: SAFE — `5 done / 15 rejected`, `roster_count = 5`, `invariant_holds = true`; UNSAFE — `7–11 done`, `roster_count = 7–11 > 5`, `invariant_holds = false`.
- **Д1.2 РПО (Закон Літтла, 30 запитів у `DISC-DPC-01`)**: розбіжність $L_{\text{theor}}$ та інтегралу $\int Q(t)dt$ становить `0.15–0.25%` ($\le 10\%$), з 100 мс семплером — `0.10–1.30%` ($\le 15\%$), 0 порушень монотонності.
- **Д1.3 та Д1.1 РПО (пакет 20 запитів)**: `custom_monitor` (`processing` p50 `420–480` мс) vs `system_channel` (`385–500` мс); `async_tasks` (`390–565` мс) vs `dedicated_threads` (`415–505` мс).
- **Д1.4 РПО (`SIGTERM`, 10 заявок)**: новий запит отримує `503` з `X-Request-ID`, 10/10 заявок доведено до `done` за ~1.56–2.20 с.
- **О1.5 РПО (Емпірична вибірка $N=500$, `scripts/empirical_metrics_500.json`)**: `done=150`, `rejected=350`, `failed=0`, `monotonic_order_violations=0`; час відповіді `POST 202`: медіана `3.2` мс (p95 `79.6` мс, p99 `85.5` мс при 50 потоках), тоді як `full_domain_execution_ms`: p50 `7654.1` мс, p95 `8136.9` мс (`queue_wait_ms` p50 `7203.4` мс, `processing_time_ms` p50 `464.0` мс, `delivery_wait_ms` p50 `57.1` мс).
- **Web О2.1 (500 студентів на 25 місць, `student-web-o21-001..500`, `WEB-CONC-25`)**: за `0.762 с` (розподіл 250 запитів на `app-a :8001` та 250 на `app-b :8002`) отримано рівно `25` відповідей `201 Created` (переможців `app-a=12`, `app-b=13`), `475` відповідей `409 Conflict`, інших статусів `0`; підсумковий стан групи: `available=0`, `taken=25/25`, `invariant_holds=true`.

### 5.2 Досліди РПО ЛР2 (`POST /v1/compute`, `scripts/measure_compute.ps1`)
- **Точність та аналітична межа похибки (О2.2, інтервал $[0, 60]$, еталон $I_{\text{ref}} = 798.7606239117$)**: для $\lambda''(t) = \frac{A}{\tau^2}e^{-t/\tau}$ максимум на $[0, 60]$ досягається при $t=0$ і дорівнює $0.5$, звідки теоретична межа похибки складеного методу трапецій становить $|E_T| \le \frac{(b-a)^3}{12n^2}\max|\lambda''(t)| = \frac{60^3 \cdot 0.5}{12 n^2} = \frac{9000}{n^2}$ (при $n \ge 10^5$ гарантується $|E_T| < 10^{-6}$, що обґрунтовує допуск звірки `1e-6`, а машинна похибка `double` порядку $\sim 10^{-11}$ при підсумовуванні не впливає на звірку). Емпірично при подвоєнні $n$ (`100 -> 200 -> 400 -> 800 -> 1600 -> 3200`, `10000 -> 20000`, `100000 -> 200000`) абсолютна похибка падає в `3.9998–4.0003` раза (`O(h^2)`): від `1.4962e-1` при $n=100$ до `3.7405e-8` при $n=200\,000$ (ідентично для `workers = 1, 2, 4` у межах `1.7e-11`).
- **Прискорення, ефективність та розкид вимірювань (`bench_n = 250\,000\,000`, 3 незалежні прогони без профайлера, О2.3)**:

| `workers` | Прогін 1 (с) | Прогін 2 (с) | Прогін 3 (с) | Min (с) | Max (с) | Розкид (с / %) | Медіана (с) | Середнє (с) | $S_{\text{med}}$ ($E_{\text{med}}$) | $S_{\text{mean}}$ ($E_{\text{mean}}$) |
| :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| `1` | `1.5614` | `1.5296` | `1.4891` | `1.4891` | `1.5614` | `0.0723` (`4.73%`) | `1.5296` | `1.5267` | `1.000` (`1.000`) | `1.000` (`1.000`) |
| `2` | `0.9056` | `0.8224` | `0.9445` | `0.8224` | `0.9445` | `0.1222` (`13.49%`) | `0.9056` | `0.8908` | `1.689` (`0.845`) | `1.714` (`0.857`) |
| `4` | `0.5167` | `0.5271` | `0.4918` | `0.4918` | `0.5271` | `0.0353` (`6.83%`) | `0.5167` | `0.5119` | `2.960` (`0.740`) | `2.983` (`0.746`) |

- **Інфраструктурна фаза `spawn + CLR init + IPC` ($n=100$, 3 прогони)**:
  - `workers=1`: медіана `0.0731 с` (`73.10 мс`, розкид `21.85 мс`), частка `4.78%` ($T_{\text{compute}} \approx 1.4565\text{ с}$).
  - `workers=2`: медіана `0.0776 с` (`77.57 мс`, розкид `13.71 мс`), частка `8.57%` ($T_{\text{compute}} \approx 0.8280\text{ с}$).
  - `workers=4`: медіана `0.0725 с` (`72.52 мс`, розкид `10.19 мс`), частка `14.03%` ($T_{\text{compute}} \approx 0.4442\text{ с}$).
- **Профілювання `dotnet-trace` і порівняння `naive -> composite` (3 прогони без профайлера, $n=250\,000\,000$)**:
  - `Exclusive CPU` на циклі інтегрування: `98.69%` (`naive`) та `97.23%` (`composite`).
  - `workers=1`: `naive` `[3.1963, 3.2245, 3.1891]` с (медіана `3.1963 с`, середнє `3.2033 с`, розкид `0.0354 с` / `1.11%`) -> `composite` `[1.5022, 1.4940, 1.4935]` с (медіана `1.4940 с`, середнє `1.4966 с`, розкид `0.0087 с` / `0.58%`) — прискорення `2.139x` за медіаною (`2.140x` за середнім).
  - `workers=4`: `naive` `[0.9961, 0.9652, 1.0363]` с (медіана `0.9961 с`, середнє `0.9992 с`, розкид `0.0710 с` / `7.13%`) -> `composite` `[0.5002, 0.5489, 0.4547]` с (медіана `0.5002 с`, середнє `0.5013 с`, розкид `0.0942 с` / `18.83%`) — прискорення `1.991x` за медіаною (`1.993x` за середнім) при незмінній точності ($I \approx 798.7606239117$).
- **Режими пам'яті (`n = 10\,000\,000` у `measure_compute.ps1`, О2.4)**:

| Режим | `workers=1` (час / `abs_err`) | `workers=2` (час / `abs_err`) | `workers=4` (час / `abs_err`) | Висновок |
| :--- | :---: | :---: | :---: | :--- |
| `none` | `0.1731 с` / `1.39e-10` | `1.0222 с` / `272.19` (`526.571603`) | `1.0276 с` / `540.96` (`257.803541`) | Втрата ~67.7% суми при $p=4$ |
| `lock` | `0.1695 с` / `1.39e-10` | `0.2924 с` / `7.21e-11` | `0.6520 с` / `5.78e-11` | Точно, але у 8.32× повільніше за `local` |
| `local` | `0.1237 с` / `8.75e-12` | `0.1113 с` / `4.38e-11` | `0.0784 с` / `1.66e-11` | Точно і найшвидше без конкуренції |

*(У швидкій перевірці `scripts/verify_all.ps1` при $n = 2\,000\,000$, $p=4$: `none` дає `218` із похибкою `580.76`, `lock` — `0.185 с` із `4.52e-10`, `local` — `0.085 с` із `3.70e-10`.)*

### 5.3 Досліди ЛР3 (Web О3.1–О3.4 і РПО О3.1–О3.4)
- **Web О3.4 (двократний послідовний запуск у реальному браузері на `:3000`)**: два послідовні натискання кнопки `runWebLab3Scenario()` пройшли по `7/7` перевірок (`401 -> вхід -> 201+GET+PATCH -> 403 -> 404/404 -> staff -> logout/401`), у `finally` скасували створений запис (`HTTP 200`) та відновили сесію `student-1` без жодної помилки консолі.
- **РПО `DPC_EXECUTION_BACKEND` (`ray` vs `local`)**:
  - `DPC_EXECUTION_BACKEND=ray`: `GET /metrics` -> `dpc_execution_backend="ray"`, заявка `done` з `worker_id = ray:ray-worker:pid-...`.
  - `DPC_EXECUTION_BACKEND=local`: `GET /metrics` -> `dpc_execution_backend="local"`, заявка `done` з `worker_id = inproc:app-a` без звернення до Ray-кластера.
- **РПО О3.2 та О3.4**: при `IN_FLIGHT_LIMIT=2` на пакеті з 6 заявок `max_in_flight_observed = 2`; при увімкненому `FAULTS=on` та прапорці `/faults/after_effect_before_ack` зафіксовано `fault.hit`, автоматичний retry у Ray і ідемпотентний підсумок `dpc_applied_effects = done | delivery_count=2`, `roster_count = 1`, `invariant_holds = true`.

---

## 6. Архітектура, контракти та протоколи дослідів ЛР4 (Web + РПО)

### 6.1 Схема даних ЛР4 (`migrations/014_lr4_async_outbox_and_spark_reports.sql`) і порівняльна межа

- **Таблиці ЛР4** (додано в міграції `014` без зміни `001`–`013`):
  - `operations` (`id`, `user_id`, `student_id`, `enrollment_id`, `request_id`, `operation_type`, `status IN ('pending','running','succeeded','failed')`, `version`, `idempotency_key`, `request_payload_hash`, `effect_id`, `result_json`, `error_code`, `error_reason`, `created_at`, `updated_at`, `started_at`, `finished_at`; `group_id` підтягується через `JOIN enrollment`) — стан асинхронної реєстрації для клієнтського опитування.
  - `outbox_events` (`seq_id`, `event_id`, `event_type`, `entity_type`, `entity_id`, `entity_version`, `occurred_at`, `payload`, `published_at`, `publish_attempts`, `last_error`) — журнал вихідних подій з частковим індексом за `published_at IS NULL`.
  - `processed_messages` (`handler_id`, `event_id`, `processed_at`) — журнал дедуплікації на стороні Kafka-консюмера (`worker`).
  - `notifications` (`id`, `user_id`, `student_id`, `enrollment_id`, `operation_id`, `kind`, `title`, `message`, `payload`, `created_at`) — підсумкові сповіщення студента (`registration.succeeded`, `registration.failed`) без API/WS ЛР5.
  - `spark_report_runs` (`run_id`, `spark_job_id`, `dataset`, `mode`, `partitions`, `salt_buckets`, `state`, `started_at`, `finished_at`, `duration_ms`, `error_message`, `plan_text`, `stage_metrics_json`, `result_json`) — історія й опубліковані знімки пакетних звітів Spark.
  - `enrollment_requests.execution_channel` (`'dpc_queue' | 'kafka_outbox'`) — розмежування каналів виконання між чергою РПО ЛР1–ЛР3 і outbox-каналом Web ЛР4.
- **Збереження вихідного режиму (до коміту `92cb00b`)**: при `REGISTRATION_EXECUTION_MODE=dpc_queue` маршрут `POST /v1/enrollments/{id}/registrations` працює через `enrollment_requests` і `RayTaskClient`; за замовчуванням у ЛР4 увімкнено `REGISTRATION_EXECUTION_MODE=kafka_outbox`.

### 6.2 Контур Web ЛР4 (О4.1–О4.5): Outbox, Kafka, `external-sim` та збої

```mermaid
sequenceDiagram
    participant Client as Web UI :3000
    participant API as app-a / app-b
    participant DB as PostgreSQL 16
    participant Pub as publisher
    participant Kafka as Kafka domain-events (3 part.)
    participant Worker as worker
    participant Sim as external-sim :8090

    Client->>API: POST /v1/enrollments/{id}/registrations (Idempotency-Key)
    API->>DB: TX: operations(pending) + outbox_events(registration.requested)
    API-->>Client: 202 Accepted (Location: /v1/operations/{op}, Retry-After: 2)
    Pub->>DB: SELECT ... WHERE published_at IS NULL FOR UPDATE SKIP LOCKED
    Pub->>Kafka: ProduceAsync(key=entity_id, event_id=event_id)
    Pub->>DB: UPDATE outbox_events SET published_at = NOW()
    Kafka-->>Worker: Consume (group=registration-worker)
    Worker->>DB: Перевірка processed_messages (skip якщо вже оброблено)
    Worker->>Sim: POST /registrations (Idempotency-Key: opId)
    Sim-->>Worker: 200 accepted (effect_id=dec-...) або 503 / rejected
    Worker->>DB: TX: processed_messages + decanate_roster + enrollment(confirmed) + operations(v3) + notifications
    Client->>API: GET /v1/operations/{op} (backoff >= Retry-After)
    API-->>Client: 200 OK (status=succeeded/failed)
```

- **Гарантії узгодженості та захисту**:
  - У межах транзакції `CreateEnrollmentAsync` додатково записуються `enrollment.created` та (при `available == 0`) `group.full` із ключем партиціонування `entity_id`.
  - Під час `operations.status IN ('pending', 'running')` спроби `PATCH /v1/enrollments/{id}`, `POST .../confirm` або `POST .../cancel` відхиляються з `409 Conflict` (`registration_in_progress`), а фонове прострочення `ExpireStaleHeldEnrollmentsAsync` пропускає такі записи; також взаємно блокується одночасна реєстрація того самого `enrollment_id` через Ray (`dpc_queue`) та Kafka (`kafka_outbox`).
  - Читання чужої або відсутньої операції `GET /v1/operations/{op}` повертає `404`.
  - При `503 Service Unavailable` від `external-sim` (`SIM_ERROR_SHARE=0.05` або `/admin/unavailable?seconds=3`) `worker` витримує `Retry-After` і виконує повторний запит з тим самим `Idempotency-Key`, **не позначаючи операцію `failed` до отримання остаточного рішення**.
  - Предметна відмова симулятора (`rejected`, наприклад `«Академічна заборгованість»`) фіксує `operations.status = failed`, створює `notifications(kind='registration.failed')`, зберігає запис у стані `held` без створення рядка в `decanate_roster`.
- **Зафіксовані живі протоколи збоїв та клієнта (Web О4.4–О4.5)**:
  - *Збій `publisher_before_send`*: прапорець `faults/publisher_before_send` викликав `fault.hit` (`exit 137`) в `publisher` з `event_id = 1b56a15a-...` до надсилання в Kafka; контейнер перезапустився за ~0.7 с і опублікував ту саму подію без втрати (`succeeded`, `v3`).
  - *Збій `after_external_before_commit`*: `external-sim` повернув `accepted` для ключа `3b73683f-...`, `worker` зафіксував `fault.hit` (`exit 137`) до коміту транзакції; після авторестарту воркер повторно звернувся з тим самим ключем, `external-sim` відповів `"event": "repeat"` без другого ефекту, а БД зафіксувала рівно `1` запис у `decanate_roster` і `1` сповіщення.
  - *Тимчасова `503` (`/admin/unavailable?seconds=3`)*: `worker` виконав 2 повтори `external_sim_temporary_unavailable` (`retry_after_s=2`) й довів операцію до `succeeded` (`v3`).
  - *Браузерний UI (`client/index.html`, `client/api.js`)*: у Chromium (`http://localhost:3000`) перевірено `#btnRunWebLab4Scenario` (`7/7`, `succeeded`) та ручне натискання **«У відомість»** — кнопка миттєво стала `disabled` (`у виконанні`), бейдж пройшов `pending -> running -> succeeded`, запис перейшов у `confirmed v2` (`effect_id=dec-26008ae0d1`) без помилок консолі чи CORS.

### 6.3 Контур РПО ЛР4 (О4.1–О4.5): Parquet зі skew, Spark SQL і відмовостійкість

- **Параметри генерації та артефакти Parquet (`tools/generate_parquet.py`, `pyarrow 19.0.1`)**:
  - `control` (`--preset control`): `20` рядків, `seed = 42`, `hot_key = DISC-001` (`8` рядків, `measured_hot_share = 0.4`), `zero_enrollment_discipline = DISC-005` (`0` записів), загальний розмір `5 312` байт (`disciplines.parquet = 2 509` Б, `enrollments_history = 2 803` Б).
  - `main` (`--preset main --rows 2000000 --hot-share 0.4 --seed 42 --parts 16`): `2 000 000` рядків у 16 партиціях, `hot_key = DISC-001` (`800 000` рядків, `measured_hot_share = 0.4`), `zero_enrollment_discipline = DISC-024`, загальний розмір `102 081 046` байт (`disciplines.parquet = 3 550` Б, `enrollments_history = 102 077 496` Б).
- **Конфігурація Spark-кластера (`configs/spark/spark-defaults.conf`, `compose.yaml`)**:
  - `Apache Spark 3.5.5` (`spark-master` + `spark-worker-1` + `spark-worker-2`, по `2` ядра та `1536 MiB` ОЗУ на воркер); `spark.sql.adaptive.enabled = false`, `spark.sql.autoBroadcastJoinThreshold = -1` (для прозорого й відтворюваного порівняння `SortMergeJoin` + `salting`), `spark.task.maxFailures = 4`, історія подій у `./data/spark/spark-events` (`/data/spark-events` у контейнері).
  - Спільний сценарій `checks.yaml` використовує виділену групу `DISC-AI-02` (без звернення до закритого `/v1/admin/reset`) та містить крок `dpc-result` (`GET /v1/enrollment-requests/{operation}`, очікується `status=done`, `recorded_in_roster=true`); для прогону без `10%` імітованих відмов за заборгованістю `external-sim` запускається з `SIM_REJECT_SHARE=0` (за замовчуванням `SIM_REJECT_SHARE=0.10`).
- **Порівняння фізичних планів (`explain("formatted")`)**:
  - **`baseline`**: `Scan parquet` (`disciplines`, `enrollments_history` з `PushedFilters: [IsNotNull(discipline_id)]`) -> `Exchange(hashpartitioning(discipline_id, 16))` -> `SortMergeJoin LeftOuter` -> двофазний `HashAggregate` (рівень дисципліни, з подальшим кешуванням для факультетів) -> `Exchange(rangepartitioning)` -> `Sort`.
  - **`salting` (`salt_buckets = 8`)**: таблиця `disciplines` розгортається (`Generate(explode(sequence(0, 7)))`), таблиця `enrollments_history` отримує детерміновану сіль `pmod(xxhash64(enrollment_id), 8)` та складений ключ `salted_key = concat_ws('#', discipline_id, salt)`, після чого `Exchange(hashpartitioning(salted_key, 16))` -> `SortMergeJoin LeftOuter` -> часткова агрегація з сіллю (`HashAggregate`) -> фінальне підсумовування по `discipline_id` без солі (`Exchange` + `HashAggregate`).
- **Очікування до запуску (РПО О4.4)**: у `baseline` із вимкненим AQE/broadcast увесь гарячий ключ `DISC-001` (`40%` = `800 000` рядків) потрапить в одну з 16 партицій join-стадії, спричинивши сильний перекіс `max/med` за записами й часом; очікується, що `salting` (`salt_buckets = 8`) розподілить гарячий ключ по 8 кошиках і різко знизить перекіс Stage 4, але додасть невеликі накладні витрати на `explode` довідника та другий `HashAggregate`.
- **Заміри РПО О4.4 на `main` (`partitions=16, salt_buckets=8`, 3 незалежні прогони, `diffs = 0` vs `reference` у всіх 6 запусках)**:

| Режим | Прогін | `run_id` | Загальний час (мс) | Stage 4 (16 задач) min / med / max (мс) | Розкид Stage 4 (мс / `max/med`) | Записи Stage 4 max / med | Перекіс записів (`max/med`) | Загальний Shuffle Read / Write (байт) |
| :--- | :---: | :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| `baseline` | 1 | `rpt-20261130075026-fffa2` | `15122.84` | `49 / 130.0 / 659` | `610` (`5.069x`) | `895 240 / 76 191.5` | `11.75x` | `155 130 096 / 77 570 213` |
| `baseline` | 2 | `rpt-20261130075047-e38e2` | `15215.95` | `52 / 142.5 / 618` | `566` (`4.337x`) | `895 240 / 76 191.5` | `11.75x` | `155 130 096 / 77 570 213` |
| `baseline` | 3 | `rpt-20261130075107-d4837` | `15076.64` | `53 / 153.0 / 596` | `543` (`3.895x`) | `895 240 / 76 191.5` | `11.75x` | `155 130 096 / 77 570 213` |
| `salting` | 1 | `rpt-20261130075127-b9160` | `15694.98` | `57 / 137.0 / 587` | `530` (`4.285x`) | `223 625 / 124 003` | `1.80x` | `80 527 374 / 80 498 826` |
| `salting` | 2 | `rpt-20261130075147-a7eab` | `15499.07` | `73 / 157.5 / 558` | `485` (`3.543x`) | `223 625 / 124 003` | `1.80x` | `80 527 374 / 80 498 826` |
| `salting` | 3 | `rpt-20261130075208-57796` | `15407.33` | `60 / 135.5 / 574` | `514` (`4.236x`) | `223 625 / 124 003` | `1.80x` | `80 527 374 / 80 498 826` |

- **Технічна інтерпретація О4.4**: двоступеневий `salting` зменшив концентрацію гарячого ключа `DISC-001` (`800 000` рядків) у 16-задачній стадії join у **4 рази за максимальним навантаженням на задачу** (`895 240 -> 223 625` рядків; співвідношення `max/med` за записами впало з `11.75x` до `1.80x`) та скоротив максимальну тривалість задачі Stage 4 (`596–659` мс -> `558–587` мс). Водночас повний час `spark-submit` у `salting` виявився на `0.3–0.5 с` більшим за `baseline` (`15.41–15.69 с` проти `15.08–15.22 с`), оскільки на 2 млн легких рядків (простий `count` без важкої бізнес-функції) фіксовані витрати запуску JVM/`spark-submit` (~`11–12 с`), розмноження таблиці `disciplines` (`Generate(explode)`) і додатковий етап `HashAggregate` перевищують виграш у самому join-шарі — цей компроміс чесно задокументовано без штучного «підганяння».
- **Відмовостійкість РПО О4.5 (`app-20261130075701-0008`, `rpt-20261130075659-a7601`)**:
  - Під час виконання `baseline` на `main` (`active_workers = 2`, `completed_tasks_at_kill = 2`) о `2026-11-30T07:57:06.676Z` виконано примусову зупинку `docker compose kill spark-worker-1`.
  - В event-лозі зафіксовано втрату виконавця (`SparkListenerExecutorRemoved` для `Executor ID: "1"`, `SparkListenerBlockManagerRemoved`, `ExecutorLostFailure`: `worker lost: 172.18.0.12:40931 got disassociated`) і `failed_tasks = 2` у Stage 2 (`Tasks 3, 5`).
  - Уцілілий `executor 0` автоматично перерахував втрачені задачі й довів звіт до `state = done` за `15 502.76 мс` з нульовою розбіжністю проти еталона (`diffs = 0`). Після `docker compose up -d spark-worker-1` кластер повернувся до `aliveworkers = 2`.
