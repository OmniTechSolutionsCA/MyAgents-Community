import Selvage.Expr

/-!
# Semantics of the CIL profile (ADR-04)

The meaning of the instructions Selvage proves rules about, after ECMA-335 Partition III. The
evaluation stack holds 32- and 64-bit integers; `bool` is an `int32` that is 0 or 1. Anything the
profile does not describe ends in `stuck`, so that no proof can rely on it:

- an operand of the wrong type, mixed operand widths, an empty stack where values are taken;
- a stack deeper than `maxStack`;
- a jump or a fall-through to an offset that is not the start of an instruction;
- a `ret` with anything but exactly the return value on the stack.

Each instruction follows its entry in ECMA-335 Partition III. A checked operation whose exact
result does not fit (`add.ovf`, `sub.ovf`, `mul.ovf`) ends in `threw`, where the runtime throws
`OverflowException`; the unchecked operations wrap. Comparisons and compare-and-branch
instructions are signed; `value1` is the deeper of the two operands.
-/

namespace Selvage.Cil

inductive SVal where
  | i32 (bits : BitVec 32)
  | i64 (bits : BitVec 64)
  deriving DecidableEq, Repr

inductive Cond where
  | eq | ne | ge | gt | le | lt
  deriving DecidableEq, Repr

inductive BinOp where
  | add | sub | mul | addOvf | subOvf | mulOvf | and | or | xor | ceq | cgt | clt
  deriving DecidableEq, Repr

inductive Instr where
  | nop
  | ldarg (index : Nat)
  | ldcI4 (value : BitVec 32)
  | ldcI8 (value : BitVec 64)
  | dup
  | pop
  | convI8
  | binop (op : BinOp)
  | br (target : Nat)
  | brfalse (target : Nat)
  | brtrue (target : Nat)
  | bcmp (cond : Cond) (target : Nat)
  | ret
  deriving DecidableEq, Repr

structure Method where
  maxStack : Nat
  code : List (Nat × Instr × Nat)
  deriving DecidableEq, Repr

def Fits32 (n : Int) : Prop := -2 ^ 31 ≤ n ∧ n < 2 ^ 31
def Fits64 (n : Int) : Prop := -2 ^ 63 ≤ n ∧ n < 2 ^ 63
instance (n : Int) : Decidable (Fits32 n) := by unfold Fits32; infer_instance
instance (n : Int) : Decidable (Fits64 n) := by unfold Fits64; infer_instance

/-- A decision inside the semantics. It is `decide p`, marked so that the step tactic decides
    exactly these conditions and nothing else. -/
def test (p : Prop) [Decidable p] : Bool := decide p

inductive Fault where
  | overflow
  | invalid
  deriving DecidableEq, Repr

/-- Result of a checked operation: the wrapped value if the exact result fits, otherwise the
    overflow fault. -/
def checked (fits : Bool) (v : SVal) : Except Fault SVal := if fits then .ok v else .error .overflow

def flag (b : Bool) : SVal := .i32 (if b then 1 else 0)

def binop : BinOp → SVal → SVal → Except Fault SVal
  | .add, .i32 a, .i32 b => .ok (.i32 (a + b))
  | .add, .i64 a, .i64 b => .ok (.i64 (a + b))
  | .sub, .i32 a, .i32 b => .ok (.i32 (a - b))
  | .sub, .i64 a, .i64 b => .ok (.i64 (a - b))
  | .mul, .i32 a, .i32 b => .ok (.i32 (a * b))
  | .mul, .i64 a, .i64 b => .ok (.i64 (a * b))
  | .addOvf, .i32 a, .i32 b => checked (test (Fits32 (a.toInt + b.toInt))) (.i32 (a + b))
  | .addOvf, .i64 a, .i64 b => checked (test (Fits64 (a.toInt + b.toInt))) (.i64 (a + b))
  | .subOvf, .i32 a, .i32 b => checked (test (Fits32 (a.toInt - b.toInt))) (.i32 (a - b))
  | .subOvf, .i64 a, .i64 b => checked (test (Fits64 (a.toInt - b.toInt))) (.i64 (a - b))
  | .mulOvf, .i32 a, .i32 b => checked (test (Fits32 (a.toInt * b.toInt))) (.i32 (a * b))
  | .mulOvf, .i64 a, .i64 b => checked (test (Fits64 (a.toInt * b.toInt))) (.i64 (a * b))
  | .and, .i32 a, .i32 b => .ok (.i32 (a &&& b))
  | .and, .i64 a, .i64 b => .ok (.i64 (a &&& b))
  | .or, .i32 a, .i32 b => .ok (.i32 (a ||| b))
  | .or, .i64 a, .i64 b => .ok (.i64 (a ||| b))
  | .xor, .i32 a, .i32 b => .ok (.i32 (a ^^^ b))
  | .xor, .i64 a, .i64 b => .ok (.i64 (a ^^^ b))
  | .ceq, .i32 a, .i32 b => .ok (flag (test (a.toInt = b.toInt)))
  | .ceq, .i64 a, .i64 b => .ok (flag (test (a.toInt = b.toInt)))
  | .cgt, .i32 a, .i32 b => .ok (flag (test (b.toInt < a.toInt)))
  | .cgt, .i64 a, .i64 b => .ok (flag (test (b.toInt < a.toInt)))
  | .clt, .i32 a, .i32 b => .ok (flag (test (a.toInt < b.toInt)))
  | .clt, .i64 a, .i64 b => .ok (flag (test (a.toInt < b.toInt)))
  | _, _, _ => .error .invalid

def compare : Cond → SVal → SVal → Option Bool
  | .eq, .i32 a, .i32 b => some (test (a.toInt = b.toInt))
  | .eq, .i64 a, .i64 b => some (test (a.toInt = b.toInt))
  | .ne, .i32 a, .i32 b => some (test (a.toInt ≠ b.toInt))
  | .ne, .i64 a, .i64 b => some (test (a.toInt ≠ b.toInt))
  | .lt, .i32 a, .i32 b => some (test (a.toInt < b.toInt))
  | .lt, .i64 a, .i64 b => some (test (a.toInt < b.toInt))
  | .le, .i32 a, .i32 b => some (test (a.toInt ≤ b.toInt))
  | .le, .i64 a, .i64 b => some (test (a.toInt ≤ b.toInt))
  | .gt, .i32 a, .i32 b => some (test (b.toInt < a.toInt))
  | .gt, .i64 a, .i64 b => some (test (b.toInt < a.toInt))
  | .ge, .i32 a, .i32 b => some (test (b.toInt ≤ a.toInt))
  | .ge, .i64 a, .i64 b => some (test (b.toInt ≤ a.toInt))
  | _, _, _ => none

def isZero : SVal → Bool
  | .i32 a => test (a.toInt = 0)
  | .i64 a => test (a.toInt = 0)

inductive Res where
  | returned (value : SVal)
  | threw
  | stuck
  | outOfFuel
  deriving DecidableEq, Repr

inductive Step where
  | next (pc : Nat) (stack : List SVal)
  | done (result : Res)

def goto (maxStack pc : Nat) (stack : List SVal) : Step :=
  if stack.length ≤ maxStack then .next pc stack else .done .stuck

def exec (maxStack : Nat) (args : List SVal) (next : Nat) (stack : List SVal) : Instr → Step
  | .nop => goto maxStack next stack
  | .ldarg i => match args[i]? with
    | some v => goto maxStack next (v :: stack)
    | none => .done .stuck
  | .ldcI4 v => goto maxStack next (.i32 v :: stack)
  | .ldcI8 v => goto maxStack next (.i64 v :: stack)
  | .dup => match stack with
    | v :: rest => goto maxStack next (v :: v :: rest)
    | [] => .done .stuck
  | .pop => match stack with
    | _ :: rest => goto maxStack next rest
    | [] => .done .stuck
  | .convI8 => match stack with
    | .i32 a :: rest => goto maxStack next (.i64 (a.signExtend 64) :: rest)
    | .i64 a :: rest => goto maxStack next (.i64 a :: rest)
    | [] => .done .stuck
  | .binop op => match stack with
    | b :: a :: rest => match binop op a b with
      | .ok v => goto maxStack next (v :: rest)
      | .error .overflow => .done .threw
      | .error .invalid => .done .stuck
    | _ => .done .stuck
  | .br t => goto maxStack t stack
  | .brfalse t => match stack with
    | v :: rest => goto maxStack (if isZero v then t else next) rest
    | [] => .done .stuck
  | .brtrue t => match stack with
    | v :: rest => goto maxStack (if isZero v then next else t) rest
    | [] => .done .stuck
  | .bcmp c t => match stack with
    | b :: a :: rest => match compare c a b with
      | some true => goto maxStack t rest
      | some false => goto maxStack next rest
      | none => .done .stuck
    | _ => .done .stuck
  | .ret => match stack with
    | [v] => .done (.returned v)
    | _ => .done .stuck

def fetch : List (Nat × Instr × Nat) → Nat → Option (Instr × Nat)
  | [], _ => none
  | (o, i, n) :: rest, pc => if o = pc then some (i, n) else fetch rest pc

def step (m : Method) (args : List SVal) (pc : Nat) (stack : List SVal) : Step :=
  match fetch m.code pc with
  | none => .done .stuck
  | some (i, next) => exec m.maxStack args next stack i

def Step.andThen : Step → (Nat → List SVal → Res) → Res
  | .next pc stack, k => k pc stack
  | .done r, _ => r

def run (m : Method) (args : List SVal) : Nat → Nat → List SVal → Res
  | 0, _, _ => .outOfFuel
  | fuel + 1, pc, stack => (step m args pc stack).andThen (run m args fuel)

def _root_.Selvage.Val.toSVal : Selvage.Val → SVal
  | .bool b => .i32 (if b then 1 else 0)
  | .int32 bits => .i32 bits
  | .int64 bits => .i64 bits
  | .uint32 bits => .i32 bits
  | .uint64 bits => .i64 bits

/-- The rule holds for the method: for all arguments of the parameter types that satisfy
    `requires`, a run from offset 0 with an empty stack returns a value of the result type that
    satisfies `ensures`. A run that throws, gets stuck or does not end satisfies nothing. -/
def Holds (contract : Selvage.Contract) (m : Method) : Prop :=
  ∀ args : List Selvage.Val, args.map Selvage.Val.ty = contract.params →
    Selvage.Holds args none contract.requires →
    ∃ result,
      (∃ fuel, run m (args.map Selvage.Val.toSVal) fuel 0 [] = .returned result.toSVal) ∧
      result.ty = contract.returns ∧
      Selvage.Holds args (some result) contract.ensures

/-- A run that returns for every fuel above `n` returns. The proofs show the run for `k + n`
    with `k` free, so that no numeral fuel has to be unfolded. -/
theorem returns_of (n : Nat) {m : Method} {args : List SVal} {r : Res}
    (h : ∀ k, run m args (k + n) 0 [] = r) : ∃ fuel, run m args fuel 0 [] = r :=
  ⟨0 + n, h 0⟩

end Selvage.Cil
