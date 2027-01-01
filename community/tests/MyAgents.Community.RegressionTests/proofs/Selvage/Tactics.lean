import Selvage.Binding
import Selvage.Cil.Run

/-!
# Standard proofs (LS-22)

Structural lemmas that decompose `Holds` over the nodes of a contract, and the tactic
`sel_unfold`, which turns a contract predicate on concrete arguments into a statement about
mathematical integers. After that `omega` closes linear integer arithmetic.

The decomposition is bounded: `sel_unfold` is a single `simp only` call over a fixed
lemma set, without search. A goal that is not closed remains as a residual goal and is
reported by the pipeline as `Unknown`; a permitted handwritten proof can close it.
-/

namespace Selvage

/-- The predicate evaluates to `false` without error. -/
def Fails (params : List Val) (result : Option Val) (predicate : Expr) : Prop :=
  eval params result predicate = .ok (.bool false)

variable {ps : List Val} {r : Option Val} {c : Bool} {l rr a b cnd : Expr}

theorem holds_and : Holds ps r (.binary .and c l rr) ↔ Holds ps r l ∧ Holds ps r rr := by
  simp only [Holds, eval]
  cases hl : eval ps r l with
  | error e => simp
  | ok v =>
    cases v with
    | bool x =>
      cases x with
      | false => simp
      | true =>
        cases hr : eval ps r rr with
        | error e => simp
        | ok w => cases w <;> simp
    | int32 _ => simp
    | int64 _ => simp
    | uint32 _ => simp
    | uint64 _ => simp

theorem fails_and : Fails ps r (.binary .and c l rr) ↔ Fails ps r l ∨ (Holds ps r l ∧ Fails ps r rr) := by
  simp only [Holds, Fails, eval]
  cases hl : eval ps r l with
  | error e => simp
  | ok v =>
    cases v with
    | bool x =>
      cases x with
      | false => simp
      | true =>
        cases hr : eval ps r rr with
        | error e => simp
        | ok w => cases w <;> simp
    | int32 _ => simp
    | int64 _ => simp
    | uint32 _ => simp
    | uint64 _ => simp

theorem holds_or : Holds ps r (.binary .or c l rr) ↔ Holds ps r l ∨ (Fails ps r l ∧ Holds ps r rr) := by
  simp only [Holds, Fails, eval]
  cases hl : eval ps r l with
  | error e => simp
  | ok v =>
    cases v with
    | bool x =>
      cases x with
      | true => simp
      | false =>
        cases hr : eval ps r rr with
        | error e => simp
        | ok w => cases w <;> simp
    | int32 _ => simp
    | int64 _ => simp
    | uint32 _ => simp
    | uint64 _ => simp

theorem fails_or : Fails ps r (.binary .or c l rr) ↔ Fails ps r l ∧ Fails ps r rr := by
  simp only [Fails, eval]
  cases hl : eval ps r l with
  | error e => simp
  | ok v =>
    cases v with
    | bool x =>
      cases x with
      | true => simp
      | false =>
        cases hr : eval ps r rr with
        | error e => simp
        | ok w => cases w <;> simp
    | int32 _ => simp
    | int64 _ => simp
    | uint32 _ => simp
    | uint64 _ => simp

theorem holds_cond : Holds ps r (.cond cnd a b) ↔
    (Holds ps r cnd ∧ Holds ps r a) ∨ (Fails ps r cnd ∧ Holds ps r b) := by
  simp only [Holds, Fails, eval]
  cases hc : eval ps r cnd with
  | error e => simp
  | ok v =>
    cases v with
    | bool x => cases x <;> simp
    | int32 _ => simp
    | int64 _ => simp
    | uint32 _ => simp
    | uint64 _ => simp

theorem holds_not : Holds ps r (.unary .not c a) ↔ Fails ps r a := by
  simp only [Holds, Fails, eval]
  cases ha : eval ps r a with
  | error e => simp
  | ok v => cases v with
    | bool x => cases x <;> simp [unop]
    | int32 _ => simp [unop]
    | int64 _ => simp [unop]
    | uint32 _ => simp [unop]
    | uint64 _ => simp [unop]

theorem fails_not : Fails ps r (.unary .not c a) ↔ Holds ps r a := by
  simp only [Holds, Fails, eval]
  cases ha : eval ps r a with
  | error e => simp
  | ok v => cases v with
    | bool x => cases x <;> simp [unop]
    | int32 _ => simp [unop]
    | int64 _ => simp [unop]
    | uint32 _ => simp [unop]
    | uint64 _ => simp [unop]

theorem fails_cond : Fails ps r (.cond cnd a b) ↔
    (Holds ps r cnd ∧ Fails ps r a) ∨ (Fails ps r cnd ∧ Fails ps r b) := by
  simp only [Holds, Fails, eval]
  cases hc : eval ps r cnd with
  | error e => simp
  | ok v =>
    cases v with
    | bool x => cases x <;> simp
    | int32 _ => simp
    | int64 _ => simp
    | uint32 _ => simp
    | uint64 _ => simp

/-- The node can only evaluate to a truth value. -/
def Expr.truth : Expr → Bool
  | .const (.bool _) | .param _ .bool | .result .bool | .unary .not _ _ => true
  | .binary .add _ _ _ | .binary .sub _ _ _ | .binary .mul _ _ _ | .binary .div _ _ _ | .binary .rem _ _ _ => false
  | .binary .bitAnd _ _ _ | .binary .bitOr _ _ _ | .binary .bitXor _ _ _ => false
  | .binary _ _ _ _ => true
  | .cond _ a b => a.truth && b.truth
  | _ => false

theorem truth_or_error (e : Expr) (h : e.truth = true) :
    Holds ps r e ∨ Fails ps r e ∨ ∃ err, eval ps r e = .error err := by
  induction e with
  | const v => cases v with
    | bool b => cases b <;> simp [Holds, Fails, eval]
    | int32 _ => simp [Expr.truth] at h
    | int64 _ => simp [Expr.truth] at h
    | uint32 _ => simp [Expr.truth] at h
    | uint64 _ => simp [Expr.truth] at h
  | param i ty => cases ty with
    | bool =>
      simp only [Holds, Fails, eval]
      cases ps[i]? with
      | none => simp
      | some v => cases v with
        | bool b => cases b <;> simp
        | int32 _ => simp
        | int64 _ => simp
        | uint32 _ => simp
        | uint64 _ => simp
    | int32 => simp [Expr.truth] at h
    | int64 => simp [Expr.truth] at h
    | uint32 => simp [Expr.truth] at h
    | uint64 => simp [Expr.truth] at h
  | result ty => cases ty with
    | bool =>
      simp only [Holds, Fails, eval]
      cases r with
      | none => simp
      | some v => cases v with
        | bool b => cases b <;> simp
        | int32 _ => simp
        | int64 _ => simp
        | uint32 _ => simp
        | uint64 _ => simp
    | int32 => simp [Expr.truth] at h
    | int64 => simp [Expr.truth] at h
    | uint32 => simp [Expr.truth] at h
    | uint64 => simp [Expr.truth] at h
  | unary op c x _ => cases op with
    | not =>
      simp only [Holds, Fails, eval]
      cases eval ps r x with
      | error e => simp
      | ok v => cases v with
        | bool b => cases b <;> simp [unop]
        | int32 _ => simp [unop]
        | int64 _ => simp [unop]
        | uint32 _ => simp [unop]
        | uint64 _ => simp [unop]
    | neg => simp [Expr.truth] at h
  | binary op c x y _ _ =>
    simp only [Holds, Fails]
    cases op <;> simp only [Expr.truth, Bool.false_eq_true] at h <;> simp only [eval] <;>
      cases eval ps r x with
      | error e => simp
      | ok v =>
        cases eval ps r y with
        | error e =>
          cases v with
          | bool t => cases t <;> simp
          | int32 _ => simp
          | int64 _ => simp
          | uint32 _ => simp
          | uint64 _ => simp
        | ok w =>
          cases v with
          | bool t => cases w with
            | bool u => cases t <;> cases u <;> simp [binop]
            | int32 _ => cases t <;> simp [binop]
            | int64 _ => cases t <;> simp [binop]
            | uint32 _ => cases t <;> simp [binop]
            | uint64 _ => cases t <;> simp [binop]
          | int32 m => cases w with
            | int32 n => first | (simp [binop, numeric]; done) | (simp [binop, numeric]; omega)
            | bool _ => simp [binop]
            | int64 _ => simp [binop]
            | uint32 _ => simp [binop]
            | uint64 _ => simp [binop]
          | int64 m => cases w with
            | int64 n => first | (simp [binop, numeric]; done) | (simp [binop, numeric]; omega)
            | bool _ => simp [binop]
            | int32 _ => simp [binop]
            | uint32 _ => simp [binop]
            | uint64 _ => simp [binop]
          | uint32 m => cases w with
            | uint32 n => first | (simp [binop, numeric]; done) | (simp [binop, numeric]; omega)
            | bool _ => simp [binop]
            | int32 _ => simp [binop]
            | int64 _ => simp [binop]
            | uint64 _ => simp [binop]
          | uint64 m => cases w with
            | uint64 n => first | (simp [binop, numeric]; done) | (simp [binop, numeric]; omega)
            | bool _ => simp [binop]
            | int32 _ => simp [binop]
            | int64 _ => simp [binop]
            | uint32 _ => simp [binop]
  | cond c x y _ hx hy =>
    simp only [Expr.truth, Bool.and_eq_true] at h
    simp only [Holds, Fails, eval]
    cases eval ps r c with
    | error e => simp
    | ok v => cases v with
      | bool t => cases t with
        | true => simpa [Holds, Fails] using hx h.1
        | false => simpa [Holds, Fails] using hy h.2
      | int32 _ => simp
      | int64 _ => simp
      | uint32 _ => simp
      | uint64 _ => simp
  | widen x _ => simp [Expr.truth] at h
  | widenUn x _ => simp [Expr.truth] at h

/-- Equality of two truth values is a statement about both sides, not about a computed value. This
    way a rule of the form `result == (condition)` falls apart into its comparisons. -/
theorem holds_eq_truth (hl : l.truth = true) (hr : rr.truth = true) :
    Holds ps r (.binary .eq c l rr) ↔ (Holds ps r l ∧ Holds ps r rr) ∨ (Fails ps r l ∧ Fails ps r rr) := by
  have a := truth_or_error (ps := ps) (r := r) l hl
  have b := truth_or_error (ps := ps) (r := r) rr hr
  simp only [Holds, Fails] at a b
  simp only [Holds, Fails, eval]
  rcases a with a | a | ⟨e, a⟩ <;> rcases b with b | b | ⟨f, b⟩ <;> simp [a, b, binop]

theorem fails_eq_truth (hl : l.truth = true) (hr : rr.truth = true) :
    Fails ps r (.binary .eq c l rr) ↔ (Holds ps r l ∧ Fails ps r rr) ∨ (Fails ps r l ∧ Holds ps r rr) := by
  have a := truth_or_error (ps := ps) (r := r) l hl
  have b := truth_or_error (ps := ps) (r := r) rr hr
  simp only [Holds, Fails] at a b
  simp only [Holds, Fails, eval]
  rcases a with a | a | ⟨e, a⟩ <;> rcases b with b | b | ⟨f, b⟩ <;> simp [a, b, binop]

theorem holds_ne_truth (hl : l.truth = true) (hr : rr.truth = true) :
    Holds ps r (.binary .ne c l rr) ↔ (Holds ps r l ∧ Fails ps r rr) ∨ (Fails ps r l ∧ Holds ps r rr) := by
  have a := truth_or_error (ps := ps) (r := r) l hl
  have b := truth_or_error (ps := ps) (r := r) rr hr
  simp only [Holds, Fails] at a b
  simp only [Holds, Fails, eval]
  rcases a with a | a | ⟨e, a⟩ <;> rcases b with b | b | ⟨f, b⟩ <;> simp [a, b, binop]

theorem fails_ne_truth (hl : l.truth = true) (hr : rr.truth = true) :
    Fails ps r (.binary .ne c l rr) ↔ (Holds ps r l ∧ Holds ps r rr) ∨ (Fails ps r l ∧ Fails ps r rr) := by
  have a := truth_or_error (ps := ps) (r := r) l hl
  have b := truth_or_error (ps := ps) (r := r) rr hr
  simp only [Holds, Fails] at a b
  simp only [Holds, Fails, eval]
  rcases a with a | a | ⟨e, a⟩ <;> rcases b with b | b | ⟨f, b⟩ <;> simp [a, b, binop]

/-- Decomposes a contract predicate completely, also through equalities of truth values. -/
macro "sel_split" : tactic => `(tactic| simp (disch := decide) only [holds_and, holds_or, holds_cond, holds_not,
  fails_and, fails_or, fails_cond, fails_not, holds_eq_truth, fails_eq_truth, holds_ne_truth, fails_ne_truth])

/-- A well-typed argument list for two `long` parameters consists of two 64-bit values. -/
theorem args_int64_int64 {args : List Val} (typed : args.map Val.ty = [.int64, .int64]) :
    ∃ x y : BitVec 64, args = [.int64 x, .int64 y] := by
  match args, typed with
  | [.int64 x, .int64 y], _ => exact ⟨x, y, rfl⟩

/-- A well-typed argument list for two `int` parameters consists of two 32-bit values. -/
theorem args_int32_int32 {args : List Val} (typed : args.map Val.ty = [.int32, .int32]) :
    ∃ x y : BitVec 32, args = [.int32 x, .int32 y] := by
  match args, typed with
  | [.int32 x, .int32 y], _ => exact ⟨x, y, rfl⟩

theorem toInt_ofInt_64 {n : Int} (fits : -2 ^ 63 ≤ n ∧ n < 2 ^ 63) : (BitVec.ofInt 64 n).toInt = n := by
  rw [BitVec.toInt_ofInt]; simp only [Int.bmod_def]; omega

theorem toInt_ofInt_32 {n : Int} (fits : -2 ^ 31 ≤ n ∧ n < 2 ^ 31) : (BitVec.ofInt 32 n).toInt = n := by
  rw [BitVec.toInt_ofInt]; simp only [Int.bmod_def]; omega

theorem toInt_range_64 (x : BitVec 64) : -2 ^ 63 ≤ x.toInt ∧ x.toInt < 2 ^ 63 := by
  have h1 := BitVec.le_toInt x
  have h2 := BitVec.toInt_lt (x := x)
  constructor <;> omega

theorem toInt_range_32 (x : BitVec 32) : -2 ^ 31 ≤ x.toInt ∧ x.toInt < 2 ^ 31 := by
  have h1 := BitVec.le_toInt x
  have h2 := BitVec.toInt_lt (x := x)
  constructor <;> omega

/-- A 32-bit value with a known integer interpretation is the corresponding literal. This allows
    finite value ranges to be enumerated completely. -/
theorem eq_ofInt_32 {x : BitVec 32} {n : Int} (h : x.toInt = n) : x = BitVec.ofInt 32 n := by
  rw [← h, BitVec.ofInt_toInt]

theorem eq_ofInt_64 {x : BitVec 64} {n : Int} (h : x.toInt = n) : x = BitVec.ofInt 64 n := by
  rw [← h, BitVec.ofInt_toInt]

/-- Turns `Holds`/`Fails` on concrete arguments into integer statements.
    `sel_unfold` acts on the goal, `sel_unfold at h` on a hypothesis. -/
syntax "sel_unfold" (" at " ident)? : tactic

macro_rules
  | `(tactic| sel_unfold) => `(tactic| (
      -- Phase 1: decompose only the structure, leaves remain as `Holds`/`Fails`.
      try simp only [holds_and, holds_or, holds_cond, holds_not, fails_and, fails_or, fails_not]
      -- Phase 2: evaluate the leaves.
      simp only [Holds, Fails, eval, binop, numeric, unop, fit64, fit32, Val.ty,
        List.getElem?_cons_zero, List.getElem?_cons_succ, List.getElem?_nil,
        ite_true, ite_false, reduceIte, reduceCtorEq,
        Except.ok.injEq, Val.bool.injEq, Val.int64.injEq, Val.int32.injEq,
        decide_eq_true_eq, decide_eq_false_iff_not, Bool.not_eq_true', Bool.not_eq_false',
        BitVec.toInt_zero, BitVec.reduceToInt, ge_iff_le, gt_iff_lt]))
  | `(tactic| sel_unfold at $h:ident) => `(tactic| (
      try simp only [holds_and, holds_or, holds_cond, holds_not, fails_and, fails_or, fails_not] at $h:ident
      simp only [Holds, Fails, eval, binop, numeric, unop, fit64, fit32, Val.ty,
        List.getElem?_cons_zero, List.getElem?_cons_succ, List.getElem?_nil,
        ite_true, ite_false, reduceIte, reduceCtorEq,
        Except.ok.injEq, Val.bool.injEq, Val.int64.injEq, Val.int32.injEq,
        decide_eq_true_eq, decide_eq_false_iff_not, Bool.not_eq_true', Bool.not_eq_false',
        BitVec.toInt_zero, BitVec.reduceToInt, ge_iff_le, gt_iff_lt] at $h:ident))

/-- Closes the linear integer statement remaining after `sel_unfold`. Range conditions
    of checked arithmetic and `toInt (ofInt n)` are discharged with `omega` as a side condition;
    for this the value ranges of the variables involved must be in the context
    (`toInt_range_64`). Whatever `omega` does not decide remains open as a residual goal. -/
macro "sel_arith" : tactic => `(tactic| (
  try simp (disch := omega) only [ite_eq_left, ite_eq_right, toInt_ofInt_64, toInt_ofInt_32, BitVec.toInt_zero, BitVec.reduceToInt,
    Except.ok.injEq, Val.bool.injEq, decide_eq_true_eq, decide_eq_false_iff_not, reduceCtorEq,
    ge_iff_le, gt_iff_lt, and_true, true_and, and_false, false_and, or_false, false_or]
  try omega))

/-- Evaluates checked arithmetic in a hypothesis: `toInt (ofInt n)` becomes `n` as soon as
    `omega` shows from the rest of the context that `n` is representable. For this the hypothesis
    remains as a copy in the context. -/
syntax "sel_facts" " at " ident : tactic

macro_rules
  | `(tactic| sel_facts at $h:ident) => `(tactic| (
      have hcopy := $h
      try simp (disch := omega) only [ite_eq_left, ite_eq_right, toInt_ofInt_64, toInt_ofInt_32, BitVec.toInt_zero, BitVec.reduceToInt,
        Except.ok.injEq, Val.bool.injEq, decide_eq_true_eq, decide_eq_false_iff_not, reduceCtorEq,
        ge_iff_le, gt_iff_lt, and_true, true_and, and_false, false_and, or_false, false_or] at $h:ident))

end Selvage

/-! Self-test of the decomposition on contract I01. -/
section SelfTest
open Selvage

private def i01 : Contract where
  params := [.int64, .int64]
  returns := .int64
  requires := .binary .and false
    (.binary .ge false (.param 0 .int64) (.const (.int64 0)))
    (.binary .ge false (.param 1 .int64) (.const (.int64 0)))
  ensures := .binary .and false
    (.binary .ge false (.result .int64) (.const (.int64 0)))
    (.cond (.binary .ge false (.param 0 .int64) (.param 1 .int64))
      (.binary .eq false (.result .int64) (.binary .sub true (.param 0 .int64) (.param 1 .int64)))
      (.binary .eq false (.result .int64) (.const (.int64 0))))

example (t p : BitVec 64) (h : Holds [.int64 t, .int64 p] none i01.requires) :
    0 ≤ t.toInt ∧ 0 ≤ p.toInt := by
  simp only [i01] at h
  sel_unfold at h
  simpa using h

example (t p res : BitVec 64) (ht : 0 ≤ t.toInt) (hp : 0 ≤ p.toInt)
    (hres : res.toInt = if p.toInt < t.toInt then t.toInt - p.toInt else 0) :
    Holds [.int64 t, .int64 p] (some (.int64 res)) i01.ensures := by
  simp only [i01]
  sel_unfold
  have rt := toInt_range_64 t
  have rp := toInt_range_64 p
  sel_arith

end SelfTest
