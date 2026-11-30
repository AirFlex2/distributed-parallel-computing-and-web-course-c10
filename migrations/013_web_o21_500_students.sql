-- 013_web_o21_500_students.sql
-- Розширення тестової вибірки для експерименту конкурентності Web О2.1:
-- 500 окремих тестових студентів (student-web-o21-001 .. student-web-o21-500) на 25 місць у групі WEB-CONC-25.
-- Тригер trg_sync_student_to_web_users (міграція 012) автоматично створює для них облікові записи web_users.

INSERT INTO student (id, email, full_name, max_disciplines, active_count, active_ects)
SELECT
    'student-web-o21-' || LPAD(gs::text, 3, '0'),
    'student.web.o21.' || LPAD(gs::text, 3, '0') || '@univ.edu.ua',
    'Студент Навантаження Web О2.1 #' || LPAD(gs::text, 3, '0'),
    5,
    0,
    0.0
FROM generate_series(1, 500) AS gs
ON CONFLICT (id) DO NOTHING;
