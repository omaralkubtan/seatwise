SELECT b.student_id AS id, s.name, s.email
FROM bookings b
JOIN students s ON s.id = b.student_id
WHERE b.session_id = @sessionId AND b.status = 'confirmed'
  AND b.student_id > @after
  AND NOT EXISTS (
      SELECT 1 FROM submissions a WHERE a.booking_id = b.id
  )
ORDER BY b.student_id
LIMIT @take;
