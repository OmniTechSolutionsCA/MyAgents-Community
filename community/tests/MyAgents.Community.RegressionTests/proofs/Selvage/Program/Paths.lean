import Selvage.Program.Decode

/-!
# Valid code on every path of a program (ADR-08, extended by ADR-05)

The runtime compiles each method as a whole and refuses it if an instruction on some path is invalid. This is the check of
`Selvage.Cil.Paths` for the larger profile: one stack shape for every offset that a path reaches, for every
method of the image, whether a run reaches the method or not.
-/

namespace Selvage.Program

/-- What the runtime distinguishes on the stack. -/
inductive Shape where
  | i32 | i64 | ref | code | size
  /-- A `Nullable<T>`. It is a reference in the model, and code that uses it as one is not valid. -/
  | optional
  /-- The address of a variable about to be set. -/
  | address
  /-- A string where the image describes strings. It is a reference in the model that must not be compared with another one. -/
  | text
  /-- The null a string may be compared with. -/
  | nothing
  /-- A struct of the assembly (ADR-23). It is a reference in the model, and code that uses it as one is not valid. -/
  | value
  /-- The address of a struct in this variable (`Address.slot`), on which its methods run. It can be read, and only its constructor writes
      through it. -/
  | this (slot : Nat)
  deriving DecidableEq, Repr

def Kind.shape : Kind → Option Shape
  | .bool | .int32 => some .i32
  | .int64 => some .i64
  | .num t => some (if t.wide then .i64 else .i32)
  | .ref _ | .items _ _ => some .ref
  | .other => none

/-- Only the described methods of `Nullable<T>` and `string` themselves (`inside`) look into the object that stands for the value. -/
def Image.shapeOf (i : Image) (inside : Bool) : Kind → Option Shape
  | .ref (some c) => some (if i.structs.contains c then .value else if inside then .ref else if i.optionals.contains c then .optional else if i.text = some c then .text else .ref)
  | k => k.shape

/-- Whether a value goes where a type is asked for. Null is a string as well. -/
def fits (want : Option Shape) (v : Shape) : Bool := want == some v || want == some .text && v == .ref

/-- For a method outside the assembly, which the model does not run or which has no use for a string, a string is an object. -/
def fitsOutside (want : Option Shape) (v : Shape) : Bool := fits want v || want == some .ref && v == .text

/-- Takes the arguments of a call from the stack; the last parameter lies on top. -/
def takeKinds (fits : Option Shape → Shape → Bool) (shape : Kind → Option Shape) (params : List Kind) (stack : List Shape) : Option (List Shape) :=
  go params.reverse stack
where
  go : List Kind → List Shape → Option (List Shape)
    | [], s => some s
    | k :: ks, v :: s => if fits (shape k) v then go ks s else none
    | _ :: _, [] => none

/-- A delegate may take or give an object where its method takes or gives a string, so no string goes through one. -/
def noText (shape : Kind → Option Shape) (kinds : List Kind) : Bool := kinds.all fun k => shape k != some .text

def afterCall (fits : Option Shape → Shape → Bool) (shape : Kind → Option Shape) (params : List Kind) (returns : Option Kind) (next : Nat) (stack : List Shape) : Option (List (Nat × List Shape)) :=
  match takeKinds fits shape params stack, returns with
  | some rest, none => some [(next, rest)]
  | some rest, some k => (shape k).map fun s => [(next, s :: rest)]
  | none, _ => none

/-- Whether `this` is the address of a struct in the method. -/
def Image.onStruct (i : Image) (m : Method) : Bool := !m.isStatic && i.structs.contains m.owner

/-- Whether an object whose field has this owner is a struct. -/
def Image.holds (i : Image) (f : Field) (v : Shape) : Bool :=
  match v with
  | .value | .this _ => i.structs.contains f.owner
  | .ref => !i.structs.contains f.owner
  | _ => false

def follow (i : Image) (m : Method) (next : Nat) (stack : List Shape) : Instr → Option (List (Nat × List Shape)) :=
  let shape := i.shapeOf (i.optionals.contains m.owner || i.text == some m.owner)
  -- An address on the stack would show what is stored to its variable.
  let store (k : Option Kind) (to : Address) := match k, stack with
    | some k, v :: s => if fits (shape k) v ∧ ¬ s.contains (.this to.slot) then some [(next, s)] else none
    | _, _ => none
  fun
  | .core c => match c, stack with
    | .nop, s => some [(next, s)]
    | .ldarg n, s => if n = 0 ∧ i.onStruct m then some [(next, .this (Address.arg 0).slot :: s)] else ((m.params[n]?).bind shape).map fun k => [(next, k :: s)]
    | .ldcI4 _, s => some [(next, .i32 :: s)]
    | .ldcI8 _, s => some [(next, .i64 :: s)]
    | .dup, v :: s => if v = .address then none else some [(next, v :: v :: s)]
    | .pop, v :: s => if v = .address then none else some [(next, s)]
    | .convI8, .i32 :: s | .convI8, .i64 :: s => some [(next, .i64 :: s)]
    | .binop .ceq, .ref :: .ref :: s | .binop .ceq, .nothing :: .ref :: s | .binop .ceq, .nothing :: .text :: s => some [(next, .i32 :: s)]
    | .binop op, .i32 :: .i32 :: s => some [(next, if op.width .w32 = .w32 then .i32 :: s else .i64 :: s)]
    | .binop op, .i64 :: .i64 :: s => some [(next, if op.width .w64 = .w32 then .i32 :: s else .i64 :: s)]
    | .br t, s => some [(t, s)]
    | .brfalse t, v :: s | .brtrue t, v :: s => if v = .i32 ∨ v = .i64 ∨ v = .ref ∨ v = .text then some [(t, s), (next, s)] else none
    | .bcmp c t, .ref :: .ref :: s => if c = .eq ∨ c = .ne then some [(t, s), (next, s)] else none
    | .bcmp _ t, .i32 :: .i32 :: s | .bcmp _ t, .i64 :: .i64 :: s => some [(t, s), (next, s)]
    | .ret, s => match m.returns, s with
      | none, [] => some []
      | some k, [v] => if fits (shape k) v then some [] else none
      | _, _ => none
    | _, _ => none
  | .starg n => if n = 0 ∧ i.onStruct m then none else store m.params[n]? (.arg n)
  | .ldloc n => ((m.locals[n]?).bind shape).map fun k => [(next, k :: stack)]
  | .stloc n => store m.locals[n]? (.loc n)
  | .nothing => some [(next, .nothing :: stack)]
  | .ldnull | .ldstr _ => some [(next, .ref :: stack)]
  | .neg | .not => match stack with
    | .i32 :: _ | .i64 :: _ => some [(next, stack)]
    | _ => none
  | .convI4 => match stack with
    | .i32 :: s | .i64 :: s | .size :: s => some [(next, .i32 :: s)]
    | _ => none
  | .convOvfI4 => match stack with
    | .i32 :: s | .i64 :: s => some [(next, .i32 :: s)]
    | _ => none
  | .num _ => match stack with
    | .i32 :: .i32 :: s => some [(next, .i32 :: s)]
    | .i64 :: .i64 :: s => some [(next, .i64 :: s)]
    | _ => none
  | .shift _ => match stack with
    | .i32 :: .i32 :: s => some [(next, .i32 :: s)]
    | .i32 :: .i64 :: s => some [(next, .i64 :: s)]
    | _ => none
  | .conv t | .convOvf t _ => match stack with
    | .i32 :: s | .i64 :: s => some [(next, (if t.wide then .i64 else .i32) :: s)]
    | _ => none
  | .flagUn c => match stack with
    | .i32 :: .i32 :: s | .i64 :: .i64 :: s => some [(next, .i32 :: s)]
    | .ref :: .ref :: s | .nothing :: .ref :: s | .nothing :: .text :: s => if c = .gt then some [(next, .i32 :: s)] else none
    | _ => none
  | .bcmpUn _ t => match stack with
    | .i32 :: .i32 :: s | .i64 :: .i64 :: s => some [(t, s), (next, s)]
    | _ => none
  | .switch ts => match stack with
    | .i32 :: s => some ((next, s) :: ts.map fun t => (t, s))
    | _ => none
  | .ldfld t => match i.field t, stack with
    | some f, v :: s => if i.holds f v then (shape f.kind).map fun k => [(next, k :: s)] else none
    | _, _ => none
  | .stfld t => match i.field t, stack with
    | some f, v :: o :: s =>
      -- Only the constructor of a struct writes to it, and only to the one it makes.
      let own := i.structs.contains f.owner
      if fits (shape f.kind) v ∧ i.holds f o ∧ (own → o = .this (Address.arg 0).slot ∧ i.onStruct m ∧ m.returns.isNone ∧ f.owner = m.owner) then some [(next, s)] else none
    | _, _ => none
  | .ldsfld t => (assoc i.statics t).map fun _ => [(next, .ref :: stack)]
  | .stsfld t => match assoc i.statics t, stack with
    | some _, .ref :: s => some [(next, s)]
    | _, _ => none
  | .ldftn t => match i.method t with
    | some m => if noText shape (m.params ++ m.returns.toList) then some [(next, .code :: stack)] else none
    | none => none
  | .throwNew _ => some []
  | .throw => match stack with
    | .ref :: _ => some []
    | _ => none
  | .ldlen => match stack with
    | .ref :: s => some [(next, .size :: s)]
    | _ => none
  | .ldelemI4 => match stack with
    | .i32 :: .ref :: s => some [(next, .i32 :: s)]
    | _ => none
  | .ldelemI8 => match stack with
    | .i32 :: .ref :: s => some [(next, .i64 :: s)]
    | _ => none
  | .ldelemRef => match stack with
    | .i32 :: .ref :: s => some [(next, .ref :: s)]
    | _ => none
  | .isinst t | .castclass t => match i.cls t, stack with
    | some _, .ref :: s => some [(next, .ref :: s)]
    | _, _ => none
  | .leave t => some [(t, [])]
  | .endfinally | .rethrow => some []
  | .address _ => none
  | .noValue => some [(next, .optional :: stack)]
  | .target => some [(next, .address :: stack)]
  | .dropTarget => match stack with
    | .address :: s => some [(next, s)]
    | _ => none
  | .asThis slot => match stack with
    | .value :: s => some [(next, .this slot :: s)]
    | _ => none
  | .newobj t => match i.method t with
    | some m => if m.isStatic ∨ m.returns.isSome then none else afterCall fits shape m.params.tail (some (.ref (some m.owner))) next stack
    | none => match assoc i.externals t, stack with
      | some .delegateNew, .code :: .ref :: s => some [(next, .ref :: s)]
      | some (.opaque params none), s => afterCall fitsOutside shape params (some (.ref none)) next s
      | some (.exception _ params), s => afterCall fitsOutside shape (List.replicate params (.ref none)) (some (.ref none)) next s
      | _, _ => none
  | .call t => match i.method t with
    | some c =>
      if i.onStruct c then
        -- `markNew` has made every other call of a constructor a `newobj`.
        if c.returns.isNone then none else match takeKinds fits shape c.params.tail stack with
        | some (.this _ :: s) => afterCall fits shape [] c.returns next s
        | _ => none
      else afterCall fits shape c.params c.returns next stack
    | none => match assoc i.externals t with
      | some .objectInit => afterCall fitsOutside shape [.ref none] none next stack
      | some .comparerNew => afterCall fitsOutside shape [.ref none, .ref none] (some (.ref none)) next stack
      | some .reverseInts => afterCall fitsOutside shape [.array .int32] (some (.ref none)) next stack
      | some .iteratorEqual => afterCall fitsOutside shape [.ref none, .ref none] (some .bool) next stack
      | some .sequenceEqual => afterCall fitsOutside shape [.ref none, .ref none, .ref none] (some .bool) next stack
      | some (.opaque params returns) => afterCall fitsOutside shape params returns next stack
      | _ => none
  | .callvirt t => match i.method t with
    | some m => if m.isStatic ∨ i.onStruct m then none else afterCall fits shape m.params m.returns next stack
    | none => match assoc i.externals t with
      | some (.delegateInvoke params returns) => if noText shape (params ++ returns.toList) then afterCall fits shape (.ref none :: params) returns next stack else none
      | some .listCount => afterCall fitsOutside shape [.ref none] (some .int32) next stack
      | some (.listItem elem) => afterCall fitsOutside shape [.ref none, .int32] (some elem) next stack
      | some (.opaque params returns) => afterCall fitsOutside shape params returns next stack
      | _ => none

abbrev Shapes := List (Nat × List Shape)

def followAt (i : Image) (m : Method) (c : Code) (pc : Nat) (stack : List Shape) : Option (List (Nat × List Shape)) :=
  match fetch c.instrs pc with
  | none => none
  | some (instr, next) => follow i m next stack instr

/-- What a value is where two paths meet: a string, if one of them brings a string and the other null (ADR-25). -/
def Shape.join (a b : Shape) : Option Shape :=
  if a = b then some a else if (a = .text ∧ b = .ref) ∨ (a = .ref ∧ b = .text) then some .text else none

def joinAll : List Shape → List Shape → Option (List Shape)
  | [], [] => some []
  | a :: as, b :: bs => match a.join b, joinAll as bs with
    | some c, some cs => some (c :: cs)
    | _, _ => none
  | _, _ => none

/-- Whether a stack is one of those that `want` describes. -/
def covers (want stack : List Shape) : Bool := joinAll want stack == some want

/-- Visits every offset with the shape of the first path that reaches it, and again where another path makes it a wider one. -/
def shapes (i : Image) (m : Method) (c : Code) : Nat → List (Nat × List Shape) → Shapes → Shapes
  | 0, _, table => table
  | _, [], table => table
  | fuel + 1, (pc, stack) :: work, table =>
    let visit (stack : List Shape) := shapes i m c fuel ((followAt i m c pc stack).getD [] ++ work) ((pc, stack) :: table.filter (·.1 != pc))
    match assoc table pc with
    | none => visit stack
    | some known => match joinAll known stack with
      | some wider => if wider = known then shapes i m c fuel work table else visit wider
      | none => shapes i m c fuel work table

/-- The stack a handler starts with. -/
def Region.shape (r : Region) : List Shape := if r.catches.isSome then [.ref] else []

/-- As in `Selvage.Cil.consistent`: a wrong table makes a valid method fail, never an invalid one pass. -/
def consistent (i : Image) (m : Method) (c : Code) (table : Shapes) : Bool :=
  assoc table 0 == some [] &&
  -- A `try` is entered, and its `finally` started, with nothing on the stack, a `catch` with the exception (ECMA-335 III.1.7.5 and I.12.4.2.8).
  c.regions.all (fun r => (assoc table r.start).all (· == []) && assoc table r.handler == some r.shape) &&
  table.all fun (pc, stack) => match followAt i m c pc stack with
    | none => false
    | some after => after.all fun (pc', stack') => decide (stack'.length ≤ c.maxStack) && (assoc table pc').any (covers · stack')

/-- An upper bound for the entries of the work list, if every offset is visited once. -/
def successors : List (Nat × Instr × Nat) → Nat
  | [] => 2
  | (_, .switch ts, _) :: rest => ts.length + 1 + successors rest
  | _ :: rest => 2 + successors rest

/-- Every path through every method of the image that has a body is valid code. Read from the bodies as they are, without `markThrows`;
    `markAddresses` has resolved the addresses, and what it left is not valid. -/
def Program.valid (p : Program) : Bool :=
  let codes := (loadAll p.image p.image.methods).getD []
  p.image.methods.all fun m => m.body == [] || match assoc codes m.token with
    | some c => consistent p.image m c (shapes p.image m c ((successors c.instrs + c.regions.length) * (c.maxStack + 1)) ((0, []) :: c.regions.map fun r => (r.handler, r.shape)) [])
    | none => false

end Selvage.Program
