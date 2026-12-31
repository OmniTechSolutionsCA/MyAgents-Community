import Selvage.Program

/-!
# Self-tests of the model of programs (ADR-05)

A small program: a class with a number and a link, a class derived from it, and methods that write fields, create
an object, call a virtual method, and create and call a delegate. The kernel runs them, also on null and on two
references to the same object, and `sel_program` proves rules about them. The last part shows bodies and images that
the model refuses.
-/

namespace Selvage.Program.Examples
open Selvage Selvage.Program

-- Only the first read of a field at a new location needs the alias condition.
private def aliasCondition (reads : List (Loc × Nat)) : Term :=
  match readBase (.arg 1) ⟨10, 1, .int64⟩ ⟨[], [], [], [], reads, none⟩ (fun _ _ => .done .tt) with
  | .assume p _ => p
  | _ => .ff

example : aliasCondition [(.arg 0, 10), (.arg 1, 11)] =
    .or (.not (.eq (.addr (.arg 1)) (.addr (.arg 0)))) (.eq (.field (.arg 1) 10) (.field (.arg 0) 10)) := by decide +kernel
example : aliasCondition [(.arg 0, 10), (.arg 1, 10)] = .tt := by decide +kernel

def cell : Kind := .ref (some 1)

/-- 20 `Pair(a, b) { a.N = 1; b.N = 2; return a.N; }`, 21 `Sub()`, 22 `virtual Id()`, 23 its override in Sub, 24 `new Sub().Id()`,
    25 `v + v` checked, 26 a delegate to 25 called with the argument, 27 `switch`, 28 `a.Id()` on any cell. -/
def image (entry : Nat) : Image where
  entry := entry
  methods := [
    ⟨20, 1, true, false, [cell, cell], some .int64, 0, [],
      [0x5E, 0x02, 0x17, 0x6A, 0x7D, 0x0A, 0x00, 0x00, 0x00, 0x03, 0x18, 0x6A, 0x7D, 0x0A, 0x00, 0x00, 0x00, 0x02, 0x7B, 0x0A, 0x00, 0x00, 0x00, 0x2A]⟩,
    ⟨21, 2, false, false, [.ref (some 2)], none, 0, [], [0x1E, 0x02, 0x28, 0x1E, 0x00, 0x00, 0x00, 0x2A]⟩,
    ⟨22, 1, false, true, [cell], some .int32, 0, [], [0x0A, 0x16, 0x2A]⟩,
    ⟨23, 2, false, false, [.ref (some 2)], some .int32, 0, [], [0x0A, 0x1D, 0x2A]⟩,
    ⟨24, 1, true, false, [], some .int32, 0, [], [0x2E, 0x73, 0x15, 0x00, 0x00, 0x00, 0x6F, 0x16, 0x00, 0x00, 0x00, 0x2A]⟩,
    ⟨25, 1, true, false, [.int32], some .int32, 0, [], [0x12, 0x02, 0x02, 0xD6, 0x2A]⟩,
    ⟨26, 1, true, false, [.int32], some .int32, 0, [],
      [0x4E, 0x14, 0xFE, 0x06, 0x19, 0x00, 0x00, 0x00, 0x73, 0x1F, 0x00, 0x00, 0x00, 0x02, 0x6F, 0x20, 0x00, 0x00, 0x00, 0x2A]⟩,
    ⟨27, 1, true, false, [.int32], some .int32, 0, [],
      [0x52, 0x02, 0x45, 0x02, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00, 0x15, 0x2A, 0x1B, 0x2A, 0x1C, 0x2A]⟩,
    ⟨28, 1, true, false, [cell], some .int32, 0, [], [0x1E, 0x02, 0x6F, 0x16, 0x00, 0x00, 0x00, 0x2A]⟩]
  externals := [(30, .objectInit), (31, .delegateNew), (32, .delegateInvoke [.int32] (some .int32))]
  fields := [⟨10, 1, .int64⟩, ⟨11, 1, cell⟩]
  classes := [⟨1, [1], false⟩, ⟨2, [2, 1], true⟩]
  overrides := [(2, 22, 23)]
  statics := []

/-- The number a run returns, or how it ends otherwise. -/
def outcome : Res → String ⊕ Int
  | .returned (some (.num (.i32 b))) _ => .inr b.toInt
  | .returned (some (.num (.i64 b))) _ => .inr b.toInt
  | .returned _ _ => .inl "returned"
  | .threw _ _ => .inl "threw"
  | .stuck => .inl "stuck"
  | .outOfFuel => .inl "out of fuel"

def start (i : Image) (heap : List Obj) (args : List Value) : String ⊕ Int :=
  match (load i).bind fun p => (enter p i.entry args).map fun f => run p 40 f ⟨heap, fun _ => .ref none⟩ with
  | some r => outcome r
  | none => .inl "no program"

/-- Two objects: one of a class the assembly does not know and that derives from class 1, and one of class 2. -/
def heap : List Obj :=
  [.inst none [1] fun t => if t = 11 then .ref (some 1) else .num (.i64 5), .inst (some 2) [2, 1] fun t => if t = 11 then .ref none else .num (.i64 6)]

def int32 (v : Int) : Value := .num (.i32 (BitVec.ofInt 32 v))

/-! ## Runs -/

example : (load (image 20)).any (·.valid) = true := by decide +kernel

example : start (image 20) heap [.ref (some 0), .ref (some 1)] = .inr 1 := by decide +kernel
-- Two parameters can be the same object; the second store is then seen through the first one.
example : start (image 20) heap [.ref (some 0), .ref (some 0)] = .inr 2 := by decide +kernel
example : start (image 20) heap [.ref none, .ref (some 0)] = .inl "threw" := by decide +kernel
example : start (image 20) heap [.ref (some 0), .ref none] = .inl "threw" := by decide +kernel
-- A virtual call runs the method of the class of the object. For an object of an unknown class there is no answer.
example : start (image 24) [] [] = .inr 7 := by decide +kernel
example : start (image 28) heap [.ref (some 1)] = .inr 7 := by decide +kernel
example : start (image 28) heap [.ref (some 0)] = .inl "stuck" := by decide +kernel
example : start (image 28) heap [.ref none] = .inl "threw" := by decide +kernel
-- `c is Sub`: yes for an object of class 2, no for null and for one of an unknown class derived from class 1.
def asks : Image := { image 29 with methods := ⟨29, 1, true, false, [cell], some .bool, 0, [], [0x2A, 0x02, 0x75, 0x02, 0x00, 0x00, 0x00, 0x14, 0xFE, 0x03, 0x2A]⟩ :: (image 29).methods }
example : [some 0, some 1, none].map (fun a => start asks heap [.ref a]) = [.inr 0, .inr 1, .inr 0] := by decide +kernel
-- `(Sub)c`: the object itself or null; a cast that fails has no answer.
def casts : Image := { image 29 with methods := ⟨29, 1, true, false, [cell], some .bool, 0, [], [0x2A, 0x02, 0x74, 0x02, 0x00, 0x00, 0x00, 0x14, 0xFE, 0x03, 0x2A]⟩ :: (image 29).methods }
example : [some 0, some 1, none].map (fun a => start casts heap [.ref a]) = [.inl "stuck", .inr 1, .inr 0] := by decide +kernel
-- A class the tables do not name has no answer, and the path check refuses it.
example : ((load { asks with classes := [⟨1, [1], false⟩] }).any (·.valid)) = false ∧ ((load asks).any (·.valid)) = true := by decide +kernel
-- A delegate runs its method; an overflow there ends the caller as well.
example : start (image 26) [] [int32 21] = .inr 42 := by decide +kernel
example : start (image 26) [] [int32 (2 ^ 30)] = .inl "threw" := by decide +kernel
-- A switch reads its operand without a sign, so -1 is behind every target.
example : (List.map (fun v => start (image 27) [] [int32 v]) [0, 1, 2, -1]) = [.inr 5, .inr 6, .inr (-1), .inr (-1)] := by decide +kernel
-- An argument of another type does not enter the method.
example : start (image 27) [] [.num (.i64 0)] = .inl "no program" := by decide +kernel

/-! ## Proofs -/

def isTrue (n : Nat) : Expr := .param n .bool
def number (v : Int) : Expr := .const (.int32 (BitVec.ofInt 32 v))

/-- Without null and without two names for one object the first field keeps its 1. -/
def pairRule : Contract where
  params := [cell, cell]
  returns := some .int64
  observe := [.isNull ⟨.arg 0, [], true⟩, .isNull ⟨.arg 1, [], true⟩, .same ⟨.arg 0, [], true⟩ ⟨.arg 1, [], true⟩, .value ⟨.arg 1, [10], false⟩ .int64]
  requires := .binary .and false (.binary .and false (.unary .not false (isTrue 0)) (.unary .not false (isTrue 1))) (.unary .not false (isTrue 2))
  ensures := .binary .and false (.binary .eq false (.result .int64) (.const (.int64 1))) (.binary .eq false (.param 3 .int64) (.const (.int64 2)))

example : pairRule.Obligation (image 20) := by sel_program 40

example : Contract.Obligation ⟨[], some .int32, [], [], .const (.bool true), .binary .eq false (.result .int32) (number 7)⟩ (image 24) := by
  sel_program 40

def twiceRule : Contract where
  params := [.int32]
  returns := some .int32
  observe := [.value ⟨.arg 0, [], true⟩ .int32]
  requires := .binary .and false (.binary .ge false (.param 0 .int32) (number 0)) (.binary .le false (.param 0 .int32) (number 1000))
  ensures := .binary .ge false (.result .int32) (.param 0 .int32)

example : twiceRule.Obligation (image 26) := by sel_program 40

/-! ## Refused images -/

def with28 (locals : List Kind) (token : Nat) (body : List Nat) : Image :=
  { image 28 with methods := [⟨28, 1, true, false, [cell], some .int32, token, locals, body⟩] }

def accepted (i : Image) : Bool := (load i).any (·.valid)

-- A local variable needs its initialisation (0x10 in the header) and the signature the table describes.
def readsLocal (flags token : Nat) : List Nat := [flags, 0x30, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, token, 0x00, 0x00, 0x11, 0x06, 0x2A]
example : accepted (with28 [.int32] 0x11000003 (readsLocal 0x13 3)) = true := by decide +kernel
example : accepted (with28 [.int32] 0x11000003 (readsLocal 0x03 3)) = false := by decide +kernel
example : accepted (with28 [.int32] 0x11000003 (readsLocal 0x13 4)) = false := by decide +kernel
example : accepted (with28 [.int64] 0x11000003 (readsLocal 0x13 3)) = false := by decide +kernel
-- A call of a method and a field that the tables do not describe; a value where a reference is needed; the end of the body without `ret`.
example : accepted (with28 [] 0 [0x1E, 0x02, 0x6F, 0x16, 0x00, 0x00, 0x00, 0x2A]) = false := by decide +kernel
example : accepted (with28 [] 0 [0x1E, 0x02, 0x7B, 0x63, 0x00, 0x00, 0x00, 0x2A]) = false := by decide +kernel
example : accepted (with28 [] 0 [0x22, 0x16, 0x7B, 0x0A, 0x00, 0x00, 0x00, 0x69, 0x2A]) = false := by decide +kernel
example : accepted (with28 [] 0 [0x06, 0x16]) = false := by decide +kernel
-- The table of a switch must lie inside the body.
example : accepted (with28 [] 0 [0x1E, 0x16, 0x45, 0xFF, 0xFF, 0xFF, 0x7F, 0x2A]) = false := by decide +kernel
-- An opcode outside the profile (0x8C, box).
example : accepted (with28 [] 0 [0x22, 0x02, 0x8C, 0x01, 0x00, 0x00, 0x02, 0x26, 0x2A]) = false := by decide +kernel

/-! ## Two arrays, entry by entry (ADR-10) -/

/-- `static bool Same(int[]? a, int[]? b)`: both null, or the same length and the same numbers. The loop starts at `start` and adds `step`. -/
def numbersImage (start step : Nat) : Image where
  entry := 40
  methods := [⟨40, 1, true, false, [.array .int32, .array .int32], some .bool, 0x11000001, [.int32],
    [0x13, 0x30, 0x03, 0x00, 0x2F, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x11, 0x02, 0x2D, 0x05, 0x03, 0x14, 0xFE, 0x01, 0x2A, 0x03, 0x2C, 0x08,
      0x02, 0x8E, 0x69, 0x03, 0x8E, 0x69, 0x2E, 0x02, 0x16, 0x2A, start, 0x0A, 0x2B, 0x0E, 0x02, 0x06, 0x94, 0x03, 0x06, 0x94, 0x2E, 0x02, 0x16, 0x2A,
      0x06, step, 0x58, 0x0A, 0x06, 0x02, 0x8E, 0x69, 0x32, 0xEC, 0x17, 0x2A]⟩]
  externals := []
  fields := []
  classes := []
  overrides := []
  statics := []

def numbersRule (same : Expr) : Contract where
  params := [.array .int32, .array .int32]
  returns := some .bool
  observe := []
  items := [⟨⟨.arg 0, [], true⟩, ⟨.arg 1, [], true⟩, [.value ⟨.arg 0, [], true⟩ .int32, .value ⟨.arg 1, [], true⟩ .int32], same, false⟩]
  requires := .const (.bool true)
  ensures := .binary .eq false (.result .bool) (.param 0 .bool)

def equalNumbers : Expr := .binary .eq false (.param 0 .int32) (.param 1 .int32)

example : (numbersRule equalNumbers).Obligation (numbersImage 0x16 0x17) := by sel_program 80

-- A loop that leaves out the first entry, one that leaves out every second, and a rule with another meaning stay open.
private theorem ignore {p : Prop} (_ : p) : True := trivial
example : True := by
  fail_if_success (refine ignore (p := (numbersRule equalNumbers).Obligation (numbersImage 0x17 0x17)) ?_; sel_program 80; done)
  fail_if_success (refine ignore (p := (numbersRule equalNumbers).Obligation (numbersImage 0x16 0x18)) ?_; sel_program 80; done)
  fail_if_success (refine ignore (p := (numbersRule (.binary .le false (.param 0 .int32) (.param 1 .int32))).Obligation (numbersImage 0x16 0x17)) ?_; sel_program 80; done)
  trivial

/-! ## Lists, the comparer that is passed, and any order (ADR-14)

The bodies are what the compiler of the pinned SDK makes of the methods in the comments. -/

def ints : Kind := .list .int32

/-- `for (var i = first; i < a.Count; i++) if (a[i] != b[i]) return false;` after the tests for null and the same length. -/
def positionsImage (first : Nat) : Image where
  entry := 5
  methods := [⟨5, 4, true, false, [ints, ints], some .bool, 0x11000001, [.int32],
    [0x13, 0x30, 0x03, 0x00, 0x40, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x11, 0x02, 0x2C, 0x03, 0x03, 0x2D, 0x05, 0x02, 0x03, 0xFE, 0x01, 0x2A,
      0x02, 0x6F, 0x11, 0x00, 0x00, 0x0A, 0x03, 0x6F, 0x11, 0x00, 0x00, 0x0A, 0x2E, 0x02, 0x16, 0x2A, first, 0x0A, 0x2B, 0x16, 0x02, 0x06, 0x6F,
      0x12, 0x00, 0x00, 0x0A, 0x03, 0x06, 0x6F, 0x12, 0x00, 0x00, 0x0A, 0x2E, 0x02, 0x16, 0x2A, 0x06, 0x17, 0x58, 0x0A, 0x06, 0x02, 0x6F, 0x11,
      0x00, 0x00, 0x0A, 0x32, 0xE1, 0x17, 0x2A]⟩]
  externals := [(0x0A000011, .listCount), (0x0A000012, .listItem .int32)]
  fields := []
  classes := []
  overrides := []
  statics := []

/-- `a.SequenceEqual(b, EqualityComparer<int>.Create(Compare))` with `Compare(x, y)` as `ceq` (1) or `clt` (4). -/
def sequenceImage (compare : Nat) : Image where
  entry := 7
  methods := [
    ⟨7, 4, true, false, [ints, ints], some .bool, 0, [],
      [0xA6, 0x02, 0x03, 0x7E, 0x05, 0x00, 0x00, 0x04, 0x25, 0x2D, 0x13, 0x26, 0x14, 0xFE, 0x06, 0x03, 0x00, 0x00, 0x06, 0x73, 0x15, 0x00, 0x00, 0x0A,
        0x25, 0x80, 0x05, 0x00, 0x00, 0x04, 0x14, 0x28, 0x16, 0x00, 0x00, 0x0A, 0x28, 0x01, 0x00, 0x00, 0x2B, 0x2A]⟩,
    ⟨0x06000003, 4, true, false, [.int32, .int32], some .bool, 0, [], [0x16, 0x02, 0x03, 0xFE, compare, 0x2A]⟩]
  externals := [(0x0A000015, .delegateNew), (0x0A000016, .comparerNew), (0x2B000001, .sequenceEqual)]
  fields := []
  classes := []
  overrides := []
  statics := [(0x04000005, .cache 0x06000003 false)]

/-- The same length, and `Count(a, a[i]) == Count(b, a[i])` for every `i`; `Count` begins at `first` and adds `step` for every hit. -/
def anyOrderImage (first step : Nat) : Image where
  entry := 15
  methods := [
    ⟨15, 4, true, false, [ints, ints], some .bool, 0x11000001, [.int32],
      [0x13, 0x30, 0x04, 0x00, 0x41, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x11, 0x02, 0x6F, 0x11, 0x00, 0x00, 0x0A, 0x03, 0x6F, 0x11, 0x00, 0x00, 0x0A,
        0x2E, 0x02, 0x16, 0x2A, 0x16, 0x0A, 0x2B, 0x22, 0x02, 0x02, 0x06, 0x6F, 0x12, 0x00, 0x00, 0x0A, 0x28, 0x0D, 0x00, 0x00, 0x06, 0x03, 0x02, 0x06,
        0x6F, 0x12, 0x00, 0x00, 0x0A, 0x28, 0x0D, 0x00, 0x00, 0x06, 0x2E, 0x02, 0x16, 0x2A, 0x06, 0x17, 0x58, 0x0A, 0x06, 0x02, 0x6F, 0x11, 0x00, 0x00,
        0x0A, 0x32, 0xD5, 0x17, 0x2A]⟩,
    ⟨0x0600000D, 4, true, false, [ints, .int32], some .int32, 0x11000002, [.int32, .int32],
      [0x13, 0x30, 0x02, 0x00, 0x23, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x11, 0x16, 0x0A, first, 0x0B, 0x2B, 0x12, 0x02, 0x07, 0x6F, 0x12, 0x00, 0x00,
        0x0A, 0x03, 0x33, 0x04, 0x06, step, 0x58, 0x0A, 0x07, 0x17, 0x58, 0x0B, 0x07, 0x02, 0x6F, 0x11, 0x00, 0x00, 0x0A, 0x32, 0xE5, 0x06, 0x2A]⟩]
  externals := [(0x0A000011, .listCount), (0x0A000012, .listItem .int32)]
  fields := []
  classes := []
  overrides := []
  statics := []

/-- Three lists: 1 2 2, 2 1 2 and 1 1 2. -/
def lists : List Obj := [.list .int32 [int32 1, int32 2, int32 2], .list .int32 [int32 2, int32 1, int32 2], .list .int32 [int32 1, int32 1, int32 2]]

def answers (i : Image) (pairs : List (Option Nat × Option Nat)) : List (String ⊕ Int) :=
  match load i with
  | some p => pairs.map fun (a, b) => match enter p i.entry [.ref a, .ref b] with
    | some f => outcome (run p 400 f ⟨lists, fun _ => .ref none⟩)
    | none => .inl "no program"
  | none => []

example : answers (positionsImage 0x16) [(some 0, some 0), (some 0, some 1), (none, none), (some 0, none)] = [.inr 1, .inr 0, .inr 1, .inr 0] := by
  decide +kernel
-- `SequenceEqual` throws for null. With `clt` the first pair decides.
example : answers (sequenceImage 1) [(some 0, some 0), (some 0, some 1), (none, some 0), (some 0, none)] =
    [.inr 1, .inr 0, .inl "threw", .inl "threw"] := by decide +kernel
example : answers (sequenceImage 4) [(some 0, some 0), (some 0, some 1)] = [.inr 0, .inr 0] := by decide +kernel
-- The same entries, but not equally often, are something else.
example : answers (anyOrderImage 0x16 0x17) [(some 0, some 1), (some 0, some 2), (some 2, some 0), (some 0, none)] =
    [.inr 1, .inr 0, .inr 0, .inl "threw"] := by decide +kernel

/-- The result is the comparison of the lists, for all lists that exist or, with `free`, also for null. -/
def listsRule (same : Expr) (anyOrder : Bool) (free : Bool := false) : Contract where
  params := [ints, ints]
  returns := some .bool
  observe := [.isNull ⟨.arg 0, [], true⟩, .isNull ⟨.arg 1, [], true⟩]
  items := [⟨⟨.arg 0, [], true⟩, ⟨.arg 1, [], true⟩, [.value ⟨.arg 0, [], true⟩ .int32, .value ⟨.arg 1, [], true⟩ .int32], same, anyOrder⟩]
  requires := if free then .const (.bool true) else .binary .and false (.unary .not false (isTrue 0)) (.unary .not false (isTrue 1))
  ensures := .binary .eq false (.result .bool) (.param 2 .bool)

example : (listsRule equalNumbers false true).Obligation (positionsImage 0x16) := by sel_program 80
example : (listsRule equalNumbers false).Obligation (sequenceImage 1) := by sel_program 40
example : (listsRule (.binary .lt false (.param 0 .int32) (.param 1 .int32)) false).Obligation (sequenceImage 4) := by sel_program 40
example : (listsRule equalNumbers true).Obligation (anyOrderImage 0x16 0x17) := by sel_program 80

-- Open stay: a loop that leaves out the first position; another comparer than the rule; null for `SequenceEqual`; the order where the
-- rule leaves it free, and the other way round; counting without the first entry; and a method that counts two for one.
example : True := by
  fail_if_success (refine ignore (p := (listsRule equalNumbers false true).Obligation (positionsImage 0x17)) ?_; sel_program 80; done)
  fail_if_success (refine ignore (p := (listsRule equalNumbers false).Obligation (sequenceImage 4)) ?_; sel_program 40; done)
  fail_if_success (refine ignore (p := (listsRule equalNumbers false true).Obligation (sequenceImage 1)) ?_; sel_program 40; done)
  fail_if_success (refine ignore (p := (listsRule equalNumbers true).Obligation (sequenceImage 1)) ?_; sel_program 40; done)
  fail_if_success (refine ignore (p := (listsRule equalNumbers true true).Obligation (positionsImage 0x16)) ?_; sel_program 80; done)
  fail_if_success (refine ignore (p := (listsRule equalNumbers false).Obligation (anyOrderImage 0x16 0x17)) ?_; sel_program 80; done)
  fail_if_success (refine ignore (p := (listsRule equalNumbers true).Obligation (anyOrderImage 0x17 0x17)) ?_; sel_program 80; done)
  fail_if_success (refine ignore (p := (listsRule equalNumbers true).Obligation (anyOrderImage 0x16 0x18)) ?_; sel_program 80; done)
  trivial

/-! A start named as data, for `requires a.N > 5` on a cell. -/

private def above (observed : Place) : Contract where
  params := [cell, .bool]
  returns := none
  observe := [.value observed .int64]
  requires := .binary .gt false (.param 0 .int64) (.const (.int64 5))
  ensures := .const (.bool true)
private def anyCell : Contract := ⟨[cell], none, [], [], .const (.bool true), .const (.bool true)⟩
private def withStatics : Image := { image 20 with statics := [(40, .instance 1), (41, .cache 25 true)] }
private def meets (s : Start) (c : Contract := above ⟨.arg 0, [10], true⟩) (i : Image := image 20) : Bool := s.check c i

example : (above ⟨.arg 0, [10], true⟩).Satisfiable (image 20) := Start.satisfies ⟨[.ref (some 0), .num (.i32 1)], [(1, [(10, .num (.i64 6))])], [], []⟩ (by decide +kernel)
-- The value does not satisfy the clause; null has no field; a derived class will do.
example : meets ⟨[.ref (some 0), .num (.i32 1)], [(1, [(10, .num (.i64 5))])], [], []⟩ = false := by decide +kernel
example : meets ⟨[.ref none, .num (.i32 1)], [], [], []⟩ = false := by decide +kernel
example : meets ⟨[.ref (some 0), .num (.i32 1)], [(2, [(10, .num (.i64 6))])], [], []⟩ = true := by decide +kernel
-- Wrong types: of an argument, of a field, a reference to nothing, too few arguments, an unknown class.
example : meets ⟨[.ref (some 0), .num (.i32 2)], [(1, [(10, .num (.i64 6))])], [], []⟩ = false := by decide +kernel
example : meets ⟨[.ref (some 0), .num (.i32 1)], [(1, [(10, .num (.i64 6)), (11, .num (.i32 0))])], [], []⟩ = false := by decide +kernel
example : meets ⟨[.ref (some 0), .num (.i32 1)], [(1, [(10, .num (.i64 6)), (11, .ref (some 1))])], [], []⟩ = false := by decide +kernel
example : meets ⟨[.ref (some 0)], [(1, [(10, .num (.i64 6))])], [], []⟩ = false := by decide +kernel
example : meets ⟨[.ref (some 0), .num (.i32 1)], [(3, [(10, .num (.i64 6))])], [], []⟩ = false := by decide +kernel
-- `this` is never null, and a static field that always holds an object is not null either.
example : meets ⟨[.ref none], [], [], []⟩ anyCell (image 22) = false := by decide +kernel
example : meets ⟨[.ref none], [], [], []⟩ anyCell (image 20) = true := by decide +kernel
example : meets ⟨[.ref none], [], [], []⟩ anyCell withStatics = false := by decide +kernel
example : meets ⟨[.ref none], [(1, [])], [(40, .ref (some 0))], []⟩ anyCell withStatics = true := by decide +kernel

-- Arrays lie behind the objects: a precondition about the entries, entries of the wrong type, another type of entry, a missing array.
private def sameNumbers : Contract := { numbersRule equalNumbers with requires := .param 0 .bool }
private def arrays (args : List Value) (made : List (Bool × Kind × List Value)) (c : Contract := sameNumbers) : Bool :=
  Start.check ⟨args, [], [], made⟩ c (numbersImage 0x16 0x17)
private def seven : List Value := [.num (.i32 7)]

example : sameNumbers.Satisfiable (numbersImage 0x16 0x17) :=
  Start.satisfies ⟨[.ref (some 0), .ref (some 1)], [], [], [(false, .int32, [.num (.i32 7)]), (false, .int32, [.num (.i32 7)])]⟩ (by decide +kernel)
example : arrays [.ref none, .ref none] [] = true := by decide +kernel
example : arrays [.ref (some 0), .ref none] [(false, .int32, seven)] = false := by decide +kernel
example : arrays [.ref (some 0), .ref (some 1)] [(false, .int32, seven), (false, .int32, [])] = false := by decide +kernel
example : arrays [.ref (some 0), .ref (some 0)] [(false, .int32, [.num (.i64 7)])] = false := by decide +kernel
example : arrays [.ref (some 0), .ref (some 0)] [(false, .int64, [.num (.i64 7)])] = false := by decide +kernel
example : arrays [.ref (some 0), .ref (some 0)] [] = false := by decide +kernel

-- A list is no array, and the other way round.
private def someLists (list : Bool) : Bool :=
  Start.check ⟨[.ref (some 0), .ref (some 0)], [], [], [(list, .int32, seven)]⟩ (listsRule equalNumbers false) (sequenceImage 1)
example : someLists true = true := by decide +kernel
example : someLists false = false := by decide +kernel
example : arrays [.ref (some 0), .ref (some 0)] [(true, .int32, seven)] = false := by decide +kernel

/-! Comparing contracts: `result = a.N + 1` for `a.N > 5`, stronger and weaker. -/

private def promise (pre post : Expr) : Contract := ⟨[cell], some .int64, [.value ⟨.arg 0, [10], true⟩ .int64, .value ⟨.arg 0, [10], false⟩ .int64], [], pre, post⟩
private def least (n : Int) : Expr := .binary .gt false (.param 0 .int64) (.const (.int64 (BitVec.ofInt 64 n)))
private def next : Expr := .binary .eq false (.result .int64) (.binary .add true (.param 0 .int64) (.const (.int64 1)))
private def unchanged : Expr := .binary .eq false (.param 0 .int64) (.param 1 .int64)

private def old : Contract := promise (least 5) next
private def wider : Contract := promise (least 4) next
private def stronger : Contract := promise (least 5) (.binary .and false next unchanged)
private def readsAfter : Contract := promise (.binary .gt false (.param 1 .int64) (.const (.int64 5))) next
example : Refines wider old := by unfold wider old promise least next; sel_refines
example : Refines stronger old := by unfold stronger old promise least next unchanged; sel_refines
-- The other way round something is missing.
example : ¬ Refines old wider := fun h =>
  absurd (h.2 [.int64 5, .int64 5] none rfl (by intro i o v ho hv; match i, ho, hv with
    | 0, ho, hv => cases ho; cases hv; exact .inl rfl
    | 1, ho, hv => cases ho; cases hv; exact .inl rfl) (by intro v h; cases h) (by decide +kernel)).1 (by decide +kernel)
example : comparable readsAfter old = false := by decide +kernel
-- Contracts about the entries of arrays are not compared.
example : comparable (numbersRule equalNumbers) (numbersRule equalNumbers) = false := by decide +kernel

/-! Every case is run: the intervals a precondition leaves, and what they do not use. -/

private def at0 (op : Op2) (n : Int) : Expr := .binary op false (.param 0 .int32) (.const (.int32 (BitVec.ofInt 32 n)))
example : span 0 (.binary .and false (at0 .ge 1) (at0 .lt 13)) = (1, 12) := by decide +kernel
example : span 0 (.binary .or false (at0 .eq 7) (at0 .eq 3)) = (3, 7) := by decide +kernel
example : span 0 (.binary .lt false (.const (.int32 5)) (.param 0 .int32)) = (6, always.2) := by decide +kernel
example : span 1 (at0 .eq 3) = always := by decide +kernel
example : Kind.int32.values (-1, 1) = [.num (.i32 (-1)), .num (.i32 0), .num (.i32 1)] := by decide +kernel
example : (Kind.int32.values (2 ^ 31 - 1, 2 ^ 40)).length = 1 := by decide +kernel

-- Arrays are no small range, whatever the rule says about them.
example : (load (numbersImage 0x16 0x17)).any (allCases (numbersRule equalNumbers) · 80) = false := by decide +kernel

-- A call that reads the heap is no small range either, although it is a plain `call`.
example : (load (sequenceImage 1)).any (fun p => p.image.externals.all (·.2.isFree)) = false := by decide +kernel

/-! ## Integers of every width and sign (issue 45), division and products (issue 25) -/

/-- A static method on numbers alone: parameters, result, body. -/
def numbers (params : List Kind) (returns : Kind) (body : List Nat) : Image where
  entry := 1
  methods := [⟨1, 9, true, false, params, some returns, 0, [], body⟩]
  externals := []
  fields := []
  classes := []
  overrides := []
  statics := []

private def bin (op : Op2) (a b : Expr) : Expr := .binary op false a b

/-- `(byte)(b & 15)`: the digits are the remainder. -/
def nibble : Contract := ⟨[.num .u8], some (.num .u8), [.value ⟨.arg 0, [], true⟩ .int32], [], .const (.bool true),
  bin .eq (.result .int32) (bin .rem (.param 0 .int32) (.const (.int32 16)))⟩
example : nibble.Obligation (numbers [.num .u8] (.num .u8) [0x16, 0x02, 0x1F, 0x0F, 0x5F, 0x2A]) := by sel_program 20

/-- `a / b` for positive divisors: the product with the divisor does not exceed `a`. -/
def share : Contract := ⟨[.num .u32, .num .u32], some (.num .u32), [.value ⟨.arg 0, [], true⟩ .uint32, .value ⟨.arg 1, [], true⟩ .uint32], [],
  bin .and (bin .gt (.param 1 .uint32) (.const (.uint32 0))) (bin .le (.param 0 .uint32) (.const (.uint32 1000))),
  bin .le (bin .mul (.result .uint32) (.param 1 .uint32)) (.param 0 .uint32)⟩
example : share.Obligation (numbers [.num .u32, .num .u32] (.num .u32) [0x12, 0x02, 0x03, 0x5C, 0x2A]) := by sel_program 20

/-- The square of a difference is not negative, but no fact says so: the statement stays open, and that is found quickly. -/
private def square : Contract := ⟨[.int32, .int32], some .int64, [.value ⟨.arg 0, [], true⟩ .int32, .value ⟨.arg 1, [], true⟩ .int32], [],
  bin .and (bin .ge (.param 0 .int32) (.const (.int32 0))) (bin .ge (.param 1 .int32) (.const (.int32 0))), bin .ge (.result .int64) (.const (.int64 0))⟩
example : True := by
  fail_if_success (refine ignore (p := square.Obligation (numbers [.int32, .int32] .int64 [0x2A, 0x02, 0x03, 0x59, 0x6A, 0x02, 0x03, 0x59, 0x6A, 0x5A, 0x2A])) ?_; sel_program 20; done)
  trivial

/-- The signed division is another instruction, and an operand of another width no operand. -/
example : start (numbers [.num .u32, .num .u32] (.num .u32) [0x12, 0x02, 0x03, 0x5C, 0x2A]) [] [.num (.i32 (-2)), .num (.i32 2)] = .inr 2147483647 := by decide +kernel
example : start (numbers [.int32, .int32] .int32 [0x12, 0x02, 0x03, 0x5B, 0x2A]) [] [.num (.i32 (-2)), .num (.i32 2)] = .inr (-1) := by decide +kernel
example : start (numbers [.int32, .int32] .int32 [0x12, 0x02, 0x03, 0x5B, 0x2A]) [] [.num (.i32 (-2147483648)), .num (.i32 (-1))] = .inl "threw" := by decide +kernel
example : start (numbers [.int32, .int32] .int32 [0x12, 0x02, 0x03, 0x5D, 0x2A]) [] [.num (.i32 1), .num (.i32 0)] = .inl "threw" := by decide +kernel

/-! ## Exceptions as a result (issue 47) -/

private def i32 (n : Int) : Expr := .const (.int32 (BitVec.ofInt 32 n))
private def both : List Observation := [.value ⟨.arg 0, [], true⟩ .int32, .value ⟨.arg 1, [], true⟩ .int32]
private theorem refused (p : Prop) (_ : p) : True := trivial

/-- `a / b` throws for a divisor of zero and for the quotient that does not fit, each with its own exception. -/
def quotientRule : Contract := ⟨[.int32, .int32], some .int32, both, [], .const (.bool true), .const (.bool true)⟩
def quotientBody : Image := numbers [.int32, .int32] .int32 [0x12, 0x02, 0x03, 0x5B, 0x2A]
def byZero : Exn × Expr := (.divideByZero, bin .eq (.param 1 .int32) (i32 0))
def tooLarge : Exn × Expr := (.overflow, bin .and (bin .eq (.param 0 .int32) (i32 (-2147483648))) (bin .eq (.param 1 .int32) (i32 (-1))))
example : quotientRule.Throwing [byZero, tooLarge] quotientBody := by sel_outcomes 20 []
/-- An exception that is not named, and one named with another type, leave the rule without a proof. -/
example : True := by fail_if_success (refine refused (quotientRule.Throwing [byZero] quotientBody) ?_; sel_outcomes 20 []; done)
                     trivial
example : True := by fail_if_success (refine refused (quotientRule.Throwing [(.overflow, byZero.2), tooLarge] quotientBody) ?_; sel_outcomes 20 []; done)
                     trivial

/-- `if (n < 0) throw new ArgumentOutOfRangeException("n"); return n;` -/
def guarded : Image := { numbers [.int32] .int32 [0x46, 0x02, 0x16, 0x2F, 0x0B, 0x72, 0x01, 0x00, 0x00, 0x70, 0x73, 0x01, 0x00, 0x00, 0x0A, 0x7A, 0x02, 0x2A] with
  externals := [(0x0A000001, .exception .argumentOutOfRange 1)] }
def guardedRule (post : Expr) : Contract := ⟨[.int32], some .int32, [.value ⟨.arg 0, [], true⟩ .int32], [], .const (.bool true), post⟩
def negative : Expr := bin .lt (.param 0 .int32) (i32 0)
def same : Expr := bin .eq (.result .int32) (.param 0 .int32)
example : (guardedRule same).Throwing [(.argumentOutOfRange, negative)] guarded := by sel_outcomes 20 []
/-- The type is exact: `ArgumentException` is a base class and still another exception. -/
example : True := by fail_if_success (refine refused ((guardedRule same).Throwing [(.argument, negative)] guarded) ?_; sel_outcomes 20 []; done)
                     trivial
/-- An exception the rule asks for and the method does not throw. -/
example : True := by fail_if_success (refine refused ((guardedRule same).Throwing [(.argumentOutOfRange, bin .le (.param 0 .int32) (i32 0))] guarded) ?_; sel_outcomes 20 []; done)
                     trivial

/-! ## Nullable (ADR-20) -/

/-- 40 `HasValue`, 41 `GetValueOrDefault(d)`, 42 `.ctor`, as the extractor describes them, and one method that uses them. -/
def optional (locals : List Kind) (body : List Nat) : Image where
  entry := 1
  methods := [⟨1, 9, true, false, [.ref (some 5), .int32], some .int32, if locals.isEmpty then 0 else 0x11000001, locals, body⟩,
    ⟨40, 5, false, false, [.ref (some 5)], some .bool, 0, [], [0x16, 0x02, 0x14, 0xFE, 0x03, 0x2A]⟩,
    ⟨41, 5, false, false, [.ref (some 5), .int32], some .int32, 0, [], [0x32, 0x02, 0x2D, 0x02, 0x03, 0x2A, 0x02, 0x7B, 0x06, 0, 0, 0, 0x2A]⟩,
    ⟨42, 5, false, false, [.ref (some 5), .int32], none, 0, [], [0x22, 0x02, 0x03, 0x7D, 0x06, 0, 0, 0, 0x2A]⟩]
  externals := []
  fields := [⟨6, 5, .int32⟩]
  classes := [⟨5, [5], true⟩]
  overrides := []
  statics := []
  optionals := [5]
/-- `ldarga.s 0; call HasValue`, and the same with `nop` between: only an address whose use follows at once stands for its value. -/
def asked : Image := optional [] [0x22, 0x0F, 0x00, 0x28, 40, 0, 0, 0, 0x2A]
example : start asked [.inst (some 5) [5] fun _ => .num (.i32 3)] [.ref (some 0), .num (.i32 1)] = .inr 1 := by decide +kernel
example : start asked [] [.ref none, .num (.i32 1)] = .inr 0 := by decide +kernel
example : (load asked).any (·.valid) = true := by decide +kernel
example : (load (optional [] [0x26, 0x0F, 0x00, 0x00, 0x28, 40, 0, 0, 0, 0x2A])).any (·.valid) = false := by decide +kernel
/-- The method called on the value itself is no valid code. -/
example : (load (optional [] [0x1E, 0x02, 0x28, 40, 0, 0, 0, 0x2A])).any (·.valid) = false := by decide +kernel
/-- `ldarga.s 0; br +0; call HasValue`: a jump lands between the address and its use. -/
example : (load (optional [] [0x2A, 0x0F, 0x00, 0x2B, 0x00, 0x28, 40, 0, 0, 0, 0x2A])).any (·.valid) = false := by decide +kernel
/-- `ldarg.0; brtrue.s +0; ldc.i4.0; ret`: a `Nullable` is no reference to test. -/
example : (load (optional [] [0x16, 0x02, 0x2D, 0x00, 0x16, 0x2A])).any (·.valid) = false := by decide +kernel
/-- `ldloca.s 0; ldarg.1; call .ctor; ldloca.s 0; ldc.i4.5; call GetValueOrDefault`, and `initobj` in place of the constructor. -/
def made : Image := optional [.ref (some 5)]
  [0x13, 0x30, 0x02, 0, 0x11, 0, 0, 0, 1, 0, 0, 0x11, 0x12, 0x00, 0x03, 0x28, 42, 0, 0, 0, 0x12, 0x00, 0x1B, 0x28, 41, 0, 0, 0, 0x2A]
def emptied : Image := optional [.ref (some 5)]
  [0x13, 0x30, 0x02, 0, 0x11, 0, 0, 0, 1, 0, 0, 0x11, 0x12, 0x00, 0xFE, 0x15, 1, 0, 0, 0x1B, 0x12, 0x00, 0x1B, 0x28, 41, 0, 0, 0, 0x2A]
example : start made [] [.ref none, .num (.i32 8)] = .inr 8 := by decide +kernel
example : start emptied [] [.ref none, .num (.i32 8)] = .inr 5 := by decide +kernel

/-! ## Structs of the assembly (ADR-23) -/

/-- The struct 5 with the field 6: 40 `X`, 42 `.ctor`, what stands for `initobj`, and one method that uses them. -/
def struct (locals : List Kind) (body : List Nat) (reader : List Nat := [0x1E, 0x02, 0x7B, 0x06, 0, 0, 0, 0x2A]) : Image where
  entry := 1
  methods := [⟨1, 9, true, false, [.ref (some 5), .int32], some .int32, if locals.isEmpty then 0 else 0x11000001, locals, body⟩,
    ⟨40, 5, false, false, [.ref (some 5)], some .int32, 0, [], reader⟩,
    ⟨42, 5, false, false, [.ref (some 5), .int32], none, 0, [], [0x22, 0x02, 0x03, 0x7D, 0x06, 0, 0, 0, 0x2A]⟩,
    ⟨zeroOf 5, 5, false, false, [.ref (some 5)], none, 0, [], [0x06, 0x2A]⟩]
  externals := []
  fields := [⟨6, 5, .int32⟩]
  classes := [⟨5, [5], true⟩]
  overrides := []
  statics := []
  structs := [5]
def fat (stack : Nat) (code : List Nat) : List Nat := [0x13, 0x30, stack, 0, code.length, 0, 0, 0, 1, 0, 0, 0x11] ++ code
def one : List Obj := [.inst (some 5) [5] fun _ => .num (.i32 3)]
/-- `ldarga.s 0; call X`, `ldarga.s 0; ldfld` and `ldarg.0; ldfld`. -/
def getter : Image := struct [] [0x22, 0x0F, 0, 0x28, 40, 0, 0, 0, 0x2A]
example : start getter one [.ref (some 0), .num (.i32 1)] = .inr 3 := by decide +kernel
example : start (struct [] [0x22, 0x0F, 0, 0x7B, 6, 0, 0, 0, 0x2A]) one [.ref (some 0), .num (.i32 1)] = .inr 3 := by decide +kernel
example : start (struct [] [0x1E, 0x02, 0x7B, 6, 0, 0, 0, 0x2A]) one [.ref (some 0), .num (.i32 1)] = .inr 3 := by decide +kernel
example : (load getter).any (·.valid) = true := by decide +kernel
/-- `ldloca.s 0; ldarg.1; call .ctor; ldloca.s 0; call X`, and `initobj` in place of the constructor: every field is zero. -/
def built : Image := struct [.ref (some 5)] (fat 2 [0x12, 0, 0x03, 0x28, 42, 0, 0, 0, 0x12, 0, 0x28, 40, 0, 0, 0, 0x2A])
def zeroed : Image := struct [.ref (some 5)] (fat 2 [0x12, 0, 0xFE, 0x15, 5, 0, 0, 0, 0x12, 0, 0x28, 40, 0, 0, 0, 0x2A])
example : start built one [.ref (some 0), .num (.i32 8)] = .inr 8 := by decide +kernel
example : start zeroed one [.ref (some 0), .num (.i32 8)] = .inr 0 := by decide +kernel
example : (load built).any (·.valid) && (load zeroed).any (·.valid) = true := by decide +kernel
/-- `ldarga.s 0; ldarg.1; call .ctor; ldarga.s 0; call X`: a new value in a parameter. -/
example : start (struct [] [0x42, 0x0F, 0, 0x03, 0x28, 42, 0, 0, 0, 0x0F, 0, 0x28, 40, 0, 0, 0, 0x2A]) one [.ref (some 0), .num (.i32 8)] = .inr 8 := by decide +kernel
/-- The method called on the value itself, a write through the address, one of a method that is no constructor, a constructor called on a
    struct that exists already, and a test of the reference: no valid code. -/
example : (load (struct [] [0x1E, 0x02, 0x28, 40, 0, 0, 0, 0x2A])).any (·.valid) = false := by decide +kernel
example : (load (struct [] [0x2E, 0x0F, 0, 0x03, 0x7D, 6, 0, 0, 0, 0x03, 0x2A])).any (·.valid) = false := by decide +kernel
example : (load (struct [] [0x1E, 0x02, 0x7B, 6, 0, 0, 0, 0x2A] [0x26, 0x02, 0x17, 0x7D, 6, 0, 0, 0, 0x17, 0x2A])).any (·.valid) = false := by decide +kernel
example : (load (struct [] [0x1E, 0x02, 0x7B, 6, 0, 0, 0, 0x2A] [0x26, 0x02, 0x17, 0x28, 42, 0, 0, 0, 0x17, 0x2A])).any (·.valid) = false := by decide +kernel
example : (load (struct [] [0x16, 0x02, 0x2D, 0x00, 0x03, 0x2A])).any (·.valid) = false := by decide +kernel
/-- `ldarga.s 0; ldloc.0; starg.s 0; call X`: the address would show the new value. -/
example : (load (struct [.ref (some 5)] (fat 2 [0x0F, 0, 0x06, 0x10, 0, 0x28, 40, 0, 0, 0, 0x2A]))).any (·.valid) = false := by decide +kernel
/-- `ldarga.s 0; ldarg.0; stloc.0; call X`: a store to another variable does not matter. -/
example : (load (struct [.ref (some 5)] (fat 2 [0x0F, 0, 0x02, 0x0A, 0x28, 40, 0, 0, 0, 0x2A]))).any (·.valid) = true := by decide +kernel
/-- The address itself is no result, and `this` of a struct is no value. -/
example : (load { struct [] [0x0E, 0x0F, 0, 0x2A] with methods := [⟨1, 9, true, false, [.ref (some 5)], some (.ref (some 5)), 0, [], [0x0E, 0x0F, 0, 0x2A]⟩] }).any (·.valid) = false := by decide +kernel
example : (load { struct [] [0x0A, 0x02, 0x2A] with methods := [⟨1, 9, true, false, [.ref (some 5)], some (.ref (some 5)), 0, [], [0x0A, 0x02, 0x2A]⟩] }).any (·.valid) = true := by decide +kernel
/-- The rule needs that the struct is not null: that is what `Requires` says about every struct. -/
def structRule (pre : Expr) : Contract := ⟨[.ref (some 5), .int32], some .int32, [.value ⟨.arg 0, [6], true⟩ .int32, .isNull ⟨.arg 0, [], true⟩], [], pre, same⟩
example : (structRule (.unary .not false (.param 1 .bool))).Obligation getter := by sel_outcomes 20 []
example : True := by fail_if_success (refine refused ((structRule (.const (.bool true))).Obligation getter) ?_; sel_outcomes 20 []; done)
                     trivial

/-! ## Loops with an invariant (issue 44) -/

/-- `int i = 0; while (i < n) i += step; return i;` -/
def counting (step : Nat) : Image := { numbers [.int32] .int32 [] with
  methods := [⟨1, 9, true, false, [.int32], some .int32, 0x11000001, [.int32],
    [0x13, 0x30, 0x02, 0x00, 0x0E, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x11,
     0x16, 0x0A, 0x2B, 0x04, 0x06, 0x16 + step, 0x58, 0x0A, 0x06, 0x02, 0x32, 0xF8, 0x06, 0x2A]⟩] }
def countingRule : Contract := ⟨[.int32], some .int32, [.value ⟨.arg 0, [], true⟩ .int32], [], bin .ge (.param 0 .int32) (i32 0), same⟩
/-- What the invariant sees: the argument of the call, the argument at the head, the local variable. -/
def counted (holds measure : Expr) : List Invariant :=
  [⟨8, [.value ⟨.arg 0, [], true⟩ .int32, .value ⟨.arg 1, [], true⟩ .int32, .value ⟨.arg 2, [], true⟩ .int32], holds, measure⟩]
def upTo : Expr := bin .and (bin .le (i32 0) (.param 2 .int32)) (bin .le (.param 2 .int32) (.param 0 .int32))
def missing : Expr := bin .sub (.param 0 .int32) (.param 2 .int32)
example : countingRule.Obligation (counting 1) := by sel_outcomes 20 (counted upTo missing)
/-- A step of zero never ends, a step of two leaves the invariant, an invariant can fail after the last round, and a measure can grow. -/
example : True := by fail_if_success (refine refused (countingRule.Obligation (counting 0)) ?_; sel_outcomes 20 (counted upTo missing); done)
                     trivial
example : True := by fail_if_success (refine refused (countingRule.Obligation (counting 2)) ?_; sel_outcomes 20 (counted upTo missing); done)
                     trivial
example : True := by fail_if_success (refine refused (countingRule.Obligation (counting 1)) ?_; sel_outcomes 20 (counted (bin .lt (.param 2 .int32) (.param 0 .int32)) missing); done)
                     trivial
example : True := by fail_if_success (refine refused (countingRule.Obligation (counting 1)) ?_; sel_outcomes 20 (counted upTo (.param 2 .int32)); done)
                     trivial
/-- A head that names no arrival gives nothing. -/
example : True := by fail_if_success (refine refused (countingRule.Obligation (counting 1)) ?_; sel_outcomes 20 ((counted upTo missing).map ({ · with head := 9 })); done)
                     trivial

/-! ## Strings (ADR-21) -/

/-- A method on two strings with the described ones: 40 `op_Equality`, 41 the constructor, and the literal `0x70000001` with the number 7. -/
def texts (params : List Kind) (returns : Kind) (body : List Nat) : Image where
  entry := 1
  methods := [⟨1, 9, true, false, params, some returns, 0, [], body⟩,
    ⟨40, 5, true, false, [.ref (some 5), .ref (some 5)], some .bool, 0, [], [0x72, 0x02, 0x2D, 0x05, 0x03, 0x14, 0xFE, 0x01, 0x2A, 0x03, 0x2D, 0x02, 0x16, 0x2A,
      0x02, 0x7B, 0x06, 0, 0, 0, 0x03, 0x7B, 0x06, 0, 0, 0, 0xFE, 0x01, 0x2A]⟩,
    ⟨41, 5, false, false, [.ref (some 5), .int64], none, 0, [], [0x22, 0x02, 0x03, 0x7D, 0x06, 0, 0, 0, 0x2A]⟩,
    ⟨0x70000001, 5, true, false, [], some (.ref (some 5)), 0, [], [0x3E, 0x21, 7, 0, 0, 0, 0, 0, 0, 0, 0x73, 41, 0, 0, 0, 0x2A]⟩]
  externals := []
  fields := [⟨6, 5, .int64⟩]
  classes := [⟨5, [5], true⟩]
  overrides := []
  statics := []
  text := some 5
private def string (n : Int) : Obj := .inst (some 5) [5] fun _ => .num (.i64 (BitVec.ofInt 64 n))
/-- `a == "..."` compares what the strings hold: another object with the same number is equal, one with another number and null are not. -/
def isSeven : Image := texts [.ref (some 5)] .bool [0x32, 0x02, 0x72, 1, 0, 0, 0x70, 0x28, 40, 0, 0, 0, 0x2A]
example : start isSeven [string 7] [.ref (some 0)] = .inr 1 := by decide +kernel
example : start isSeven [string 8] [.ref (some 0)] = .inr 0 := by decide +kernel
example : start isSeven [] [.ref none] = .inr 0 := by decide +kernel
/-- Valid code compares a string with null, but not with another string, and gives it neither to an object nor to a delegate. -/
private def acceptedText (i : Image) : Bool := match load i with | some p => p.valid | none => false
private def pair : List Kind := [.ref (some 5), .ref (some 5)]
example : acceptedText isSeven = true := by decide +kernel
example : acceptedText (texts pair .bool [0x16, 0x02, 0x14, 0xFE, 0x01, 0x2A]) = true := by decide +kernel
example : acceptedText (texts pair .bool [0x16, 0x02, 0x03, 0xFE, 0x01, 0x2A]) = false := by decide +kernel
example : acceptedText (texts pair (.ref none) [0x0A, 0x02, 0x2A]) = false := by decide +kernel
example : acceptedText (texts pair (.ref (some 5)) [0x0A, 0x14, 0x2A]) = true := by decide +kernel
example : acceptedText (texts pair .bool [0x26, 0xFE, 0x06, 1, 0, 0, 0, 0x26, 0x16, 0x2A]) = false := by decide +kernel

/-! ## Constants in static fields (ADR-22) -/

/-- `return a + F;` with `static readonly int F = 7`, and the same without the method that says what `F` holds. -/
def constant (known : Bool) : Image := { numbers [.int32] .int32 [0x22, 0x02, 0x7E, 1, 0, 0, 0x04, 0x58, 0x2A] with
  methods := (numbers [.int32] .int32 [0x22, 0x02, 0x7E, 1, 0, 0, 0x04, 0x58, 0x2A]).methods ++ if known then [⟨0x04000001, 9, true, false, [], some .int32, 0, [], [0x0A, 0x1D, 0x2A]⟩] else [] }
example : start (constant true) [] [.num (.i32 5)] = .inr 12 := by decide +kernel
example : start (constant false) [] [.num (.i32 5)] = .inl "stuck" := by decide +kernel

/-! ## Protected regions (ADR-26) -/

/-- `try { x = checked(a + 1); } finally { <last> } return x;` in a body of 32 bytes with one small clause, which starts at `start` and is of the given kind. -/
def guarding (kind start : Nat) (last : List Nat) (type : Nat := 0) : Image := { numbers [.int32] .int32 [] with
  methods := [⟨1, 9, true, false, [.int32], some .int32, 0x11000001, [.int32],
    [0x1B, 0x30, 2, 0, 16, 0, 0, 0, 1, 0, 0, 0x11, 0x02, 0x17, 0xD6, 0x0A, 0xDE, 0x08] ++ last ++ [if kind = 0 then 0x00 else 0xDC, 0x06, 0x2A,
      0x01, 0x10, 0, 0, kind, 0, start, 0, 6 - start, 6, 0, 8, type, 0, 0, 0]⟩]
  caught := [(1, [.overflow, .other]), (2, [.overflow]), (3, [.divideByZero])] }
/-- `x = 7 - x;`, then an instruction that does nothing. -/
def changes : List Nat := [0x1D, 0x06, 0x59, 0x0A, 0x00, 0x00, 0x00]
example : start (guarding 2 0 changes) [] [.num (.i32 2)] = .inr 4 := by decide +kernel
example : start (guarding 2 0 changes) [] [.num (.i32 2147483647)] = .inl "threw" := by decide +kernel
/-- A `finally` that divides by zero ends in that exception, whether or not there was one before. -/
def divides : List Nat := [0x1D, 0x16, 0x5B, 0x0A, 0x00, 0x00, 0x00]
example : start (guarding 2 0 divides) [] [.num (.i32 2147483647)] = .inl "threw" := by decide +kernel
/-- `catch { x = 9; }`: for everything, for the exception that is raised, for another one, and for a type nothing is said about. -/
def catches : List Nat := [0x26, 0x1F, 0x09, 0x0A, 0x00, 0x00, 0xDE]
example : start (guarding 0 0 catches 1) [] [.num (.i32 2)] = .inr 3 := by decide +kernel
example : start (guarding 0 0 catches 1) [] [.num (.i32 2147483647)] = .inr 9 := by decide +kernel
example : start (guarding 0 0 catches 2) [] [.num (.i32 2147483647)] = .inr 9 := by decide +kernel
example : start (guarding 0 0 catches 3) [] [.num (.i32 2147483647)] = .inl "threw" := by decide +kernel
example : start (guarding 0 0 catches 4) [] [.num (.i32 2147483647)] = .inl "stuck" := by decide +kernel
private def reads (i : Image) : Bool := match load i with | some p => p.valid | none => false
example : reads (guarding 2 0 changes) = true := by decide +kernel
example : reads (guarding 2 0 divides) = true := by decide +kernel
/-- A filter, a `try` that is entered with a value on the stack, and a handler that runs over its end are not read. -/
example : reads (guarding 1 0 changes) = false := by decide +kernel
example : reads (guarding 2 1 changes) = false := by decide +kernel
example : reads (guarding 0 0 changes 1) = false := by decide +kernel
/-- `throw;` in a `catch` goes on with the exception. In a `finally` there is none to go on with, and a `catch` does not end like a `finally`. -/
example : start (guarding 0 0 [0x26, 0xFE, 0x1A, 0x00, 0x00, 0x00, 0xDE] 1) [] [.num (.i32 2147483647)] = .inl "threw" := by decide +kernel
example : reads (guarding 2 0 [0xFE, 0x1A, 0x00, 0x00, 0x00, 0x00, 0x00]) = false := by decide +kernel
example : reads (guarding 0 0 [0x26, 0xDC, 0x00, 0x00, 0x00, 0x00, 0xDE] 1) = false := by decide +kernel

end Selvage.Program.Examples
