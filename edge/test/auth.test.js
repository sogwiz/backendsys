import { test } from "node:test";
import assert from "node:assert/strict";
import jwt from "jsonwebtoken";
import { verifyToken, canJoinTable } from "../src/auth.js";

const SECRET = "unit-secret";

test("verifyToken returns identity for a valid token", () => {
  const token = jwt.sign({ sub: "user-1", tables: ["t1", "t2"] }, SECRET);
  const user = verifyToken(token, SECRET);
  assert.equal(user.userId, "user-1");
  assert.deepEqual(user.tables, ["t1", "t2"]);
});

test("verifyToken defaults tables to null when absent", () => {
  const token = jwt.sign({ sub: "user-1" }, SECRET);
  assert.equal(verifyToken(token, SECRET).tables, null);
});

test("verifyToken rejects a missing token", () => {
  assert.throws(() => verifyToken(undefined, SECRET), /missing token/);
});

test("verifyToken rejects a token with no subject", () => {
  const token = jwt.sign({ foo: "bar" }, SECRET);
  assert.throws(() => verifyToken(token, SECRET), /missing subject/);
});

test("verifyToken rejects a wrong-secret signature", () => {
  const token = jwt.sign({ sub: "u" }, "other-secret");
  assert.throws(() => verifyToken(token, SECRET));
});

test("verifyToken rejects an expired token", () => {
  const token = jwt.sign({ sub: "u" }, SECRET, { expiresIn: -10 });
  assert.throws(() => verifyToken(token, SECRET));
});

test("canJoinTable permits any table when no allowlist", () => {
  assert.equal(canJoinTable({ userId: "u", tables: null }, "t99"), true);
});

test("canJoinTable enforces the allowlist when present", () => {
  const user = { userId: "u", tables: ["t1"] };
  assert.equal(canJoinTable(user, "t1"), true);
  assert.equal(canJoinTable(user, "t2"), false);
});
