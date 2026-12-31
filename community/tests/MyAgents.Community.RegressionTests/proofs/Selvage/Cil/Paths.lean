import Selvage.Cil.Semantics

/-!
# Valid code on every reachable path (ADR-08)

The runtime compiles a method as a whole and refuses it with `InvalidProgramException` when an instruction
on any path is invalid, whatever the arguments are; where it tolerates different widths, it cuts values off. `run` judges only the path of one input. So the
obligation asks for `Valid` as well: there is one stack shape (the widths of the values on the stack) for
every offset that some path reaches, a branch taken either way, and each instruction finds the operands it
needs and leaves the shape its successors expect (ECMA-335 III.1.7.5 and III.1.8.1.3).

`shapes` computes the table, `consistent` checks it. Only `consistent` matters for what `Valid` means: a
wrong table can make a valid method fail, never an invalid one pass. Code that no path reaches is not
looked at, as in the runtime. `ConformanceLaws.valid_never_stuck` proves that a valid method never gets stuck.
-/

namespace Selvage.Cil

inductive Width where
  | w32
  | w64
  deriving DecidableEq, Repr

def SVal.width : SVal → Width
  | .i32 _ => .w32
  | .i64 _ => .w64

def _root_.Selvage.Ty.width : Selvage.Ty → Width
  | .bool | .int32 => .w32
  | .int64 => .w64
  | .uint32 => .w32
  | .uint64 => .w64

/-- The result of a comparison is an `int32`; every other operation keeps the width of its operands. -/
def BinOp.width : BinOp → Width → Width
  | .ceq, _ | .cgt, _ | .clt, _ => .w32
  | _, w => w

/-- The offsets an instruction can continue at, with the stack shape there; `none` if it is invalid here. -/
def follow (params : List Width) (returns : Width) (next : Nat) (stack : List Width) : Instr → Option (List (Nat × List Width))
  | .nop => some [(next, stack)]
  | .ldarg i => params[i]?.map fun w => [(next, w :: stack)]
  | .ldcI4 _ => some [(next, .w32 :: stack)]
  | .ldcI8 _ => some [(next, .w64 :: stack)]
  | .dup => match stack with
    | w :: rest => some [(next, w :: w :: rest)]
    | [] => none
  | .pop => match stack with
    | _ :: rest => some [(next, rest)]
    | [] => none
  | .convI8 => match stack with
    | _ :: rest => some [(next, .w64 :: rest)]
    | [] => none
  | .binop op => match stack with
    | b :: a :: rest => if a = b then some [(next, op.width a :: rest)] else none
    | _ => none
  | .br t => some [(t, stack)]
  | .brfalse t | .brtrue t => match stack with
    | _ :: rest => some [(t, rest), (next, rest)]
    | [] => none
  | .bcmp _ t => match stack with
    | b :: a :: rest => if a = b then some [(t, rest), (next, rest)] else none
    | _ => none
  | .ret => if stack = [returns] then some [] else none

abbrev Shapes := List (Nat × List Width)

def shapeAt : Shapes → Nat → Option (List Width)
  | [], _ => none
  | (o, s) :: rest, pc => if o = pc then some s else shapeAt rest pc

def followAt (m : Method) (params : List Width) (returns : Width) (pc : Nat) (stack : List Width) : Option (List (Nat × List Width)) :=
  match fetch m.code pc with
  | none => none
  | some (i, next) => follow params returns next stack i

/-- Visits every offset once, with the shape of the first path that reaches it. -/
def shapes (m : Method) (params : List Width) (returns : Width) : Nat → List (Nat × List Width) → Shapes → Shapes
  | 0, _, table => table
  | _, [], table => table
  | fuel + 1, (pc, stack) :: work, table =>
    if (shapeAt table pc).isSome then shapes m params returns fuel work table
    else shapes m params returns fuel ((followAt m params returns pc stack).getD [] ++ work) ((pc, stack) :: table)

/-- The method starts with an empty stack, and every entry of the table leads only to entries of the table,
    with exactly their shape and within `maxStack`. -/
def consistent (m : Method) (params : List Width) (returns : Width) (table : Shapes) : Bool :=
  shapeAt table 0 == some [] &&
  table.all fun (pc, stack) => match followAt m params returns pc stack with
    | none => false
    | some after => after.all fun (pc', stack') => decide (stack'.length ≤ m.maxStack) && shapeAt table pc' == some stack'

/-- Every path through the method is valid code for these parameter and result types. An instruction adds at
    most two entries to the work list, which bounds the fuel. -/
def Valid (params : List Selvage.Ty) (returns : Selvage.Ty) (m : Method) : Prop :=
  let ps := params.map Selvage.Ty.width
  consistent m ps returns.width (shapes m ps returns.width (2 * m.code.length + 2) [(0, [])] []) = true

instance (params : List Selvage.Ty) (returns : Selvage.Ty) (m : Method) : Decidable (Valid params returns m) := by
  unfold Valid; infer_instance

end Selvage.Cil
