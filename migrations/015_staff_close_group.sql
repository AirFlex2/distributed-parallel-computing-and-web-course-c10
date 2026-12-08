-- Міграція 015: Виділена тестова група для перевірки дії персоналу POST /v1/groups/DISC-STAFF-CLOSE/close (Web О3.2)
-- Позначена is_test_only = TRUE та dpc_sandbox_enabled = FALSE, щоб її закриття під час перевірок
-- не впливало на інші дисципліни та автоматизовані сценарії (Web О1.4–О4.4, РПО О1.1–О4.5, спільний сценарій).

INSERT INTO discipline (id, code, title, ects, is_test_only) VALUES
    ('DISC-STAFF-TEST', 'CS-STAFF-O32', 'Тестова дисципліна для закриття набору персоналом (О3.2 Web)', 4.0, TRUE)
ON CONFLICT (id) DO NOTHING;

INSERT INTO discipline_group (
    id, discipline_id, group_code, seats, available,
    opens_at, closes_at, university_tz, closed, dpc_sandbox_enabled
) VALUES
    ('DISC-STAFF-CLOSE', 'DISC-STAFF-TEST', 'STAFF-CLOSE-G1', 10, 10, '2025-01-01T08:00:00Z', '2027-12-31T20:00:00Z', 'Europe/Kyiv', FALSE, FALSE)
ON CONFLICT (id) DO NOTHING;
