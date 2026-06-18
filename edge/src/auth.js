import jwt from "jsonwebtoken";

// Pure token verification — the unit-testable core of authentication.
// Returns the authenticated identity, or throws on a missing/invalid/expired
// token. `sub` is the user id; `tables` (optional) is an allowlist of table ids
// the user may join (null = no per-token restriction, authorize elsewhere).
export function verifyToken(token, secret) {
  if (!token) throw new Error("missing token");
  const payload = jwt.verify(token, secret); // throws TokenExpiredError / JsonWebTokenError
  if (!payload.sub) throw new Error("token missing subject");
  return {
    userId: String(payload.sub),
    tables: Array.isArray(payload.tables) ? payload.tables.map(String) : null,
  };
}

// Socket.IO connection middleware: authenticate from `handshake.auth.token`.
// The edge holds no business logic, but it MUST establish identity here so the
// engine can trust the `userId` stamped onto every command.
export function authMiddleware(secret) {
  return (socket, next) => {
    try {
      socket.data.user = verifyToken(socket.handshake.auth?.token, secret);
      next();
    } catch {
      next(new Error("unauthorized"));
    }
  };
}

// May this authenticated user join this table? Honors a per-token allowlist when
// present; otherwise permits (table-level authz is the engine/ledger's job).
export function canJoinTable(user, tableId) {
  if (!user) return false;
  if (user.tables == null) return true;
  return user.tables.includes(String(tableId));
}
