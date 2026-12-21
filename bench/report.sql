-- Run with psql -X -v ON_ERROR_STOP=1 -f bench/report.sql in a scratch DB.
-- The schema and generated data disappear on rollback or disconnect.
BEGIN;
CREATE SCHEMA seatwise_benchmark;
SET LOCAL search_path = seatwise_benchmark;
\ir ../Seatwise.Api/Sql/schema.sql

INSERT INTO students
SELECT i,'Student '||i,i||'@example.test' FROM generate_series(1,100000) i;
INSERT INTO sessions(subject, starts_at, ends_at, capacity, fee, question)
SELECT 'Exam '||i, now(), now()+interval '1 hour',100000,40,'Sample'
FROM generate_series(1,10) i;
INSERT INTO bookings(session_id,student_id,status,expires_at)
SELECT s.id, u.id, CASE WHEN u.id%5=0 THEN 'cancelled' ELSE 'confirmed' END, now()
FROM sessions s CROSS JOIN students u;
INSERT INTO submissions(booking_id, answer)
SELECT id,'Sample' FROM bookings WHERE status='confirmed' AND student_id%4<>0;
ANALYZE students;
ANALYZE bookings;
ANALYZE submissions;

-- Same query as the API with an optional OFFSET for the comparison.
PREPARE page(int,int,int,int) AS
SELECT b.student_id AS id, s.name, s.email
FROM bookings b
JOIN students s ON s.id = b.student_id
WHERE b.session_id = $1 AND b.status = 'confirmed'
  AND b.student_id > $2
  AND NOT EXISTS (
      SELECT 1 FROM submissions a WHERE a.booking_id = b.id
  )
ORDER BY b.student_id
LIMIT $3 OFFSET $4;

SET LOCAL plan_cache_mode = force_custom_plan;
-- 20,000 missing per session. Both deep queries return the same 51 IDs.
-- Warm up once, then record five executions of each case.
\o
SELECT format('EXPLAIN (ANALYZE, BUFFERS) EXECUTE page(5,%s,51,%s)',cursor_id,skip)
FROM generate_series(0,5) run
CROSS JOIN (VALUES (1,0,0),(2,80000,0),(3,0,16000)) AS cases(n,cursor_id,skip)
ORDER BY run,n
\gexec
ROLLBACK;
