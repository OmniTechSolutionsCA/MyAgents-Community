import Selvage.Program.Paths

/-!
# Rules about programs with objects (ADR-05)

A rule speaks about the parameters, about fields that can be reached from them, and about the result. Its
expressions are those of `Selvage.Expr`; each `param i` is the value of the `i`-th entry of `observe`.
A place that does not exist, because a reference on the way is null, has no value: an expression that needs it is an
error, so that a precondition with it does not hold and a postcondition with it is violated.

Object parameters are arbitrary: the obligation quantifies over every heap that fits the types, so over
null, every value of the fields, objects of unknown subclasses, and parameters that are the same object. A constructor promises nothing.
Only `this` is not null; C# calls an instance method on an object.
-/

namespace Selvage.Program
open Selvage

inductive Root where
  | arg (index : Nat)
  | result
  deriving DecidableEq, Repr

/-- A place: from a parameter, as passed, or the result, along these fields. `old` reads the fields as they
    were before the call, otherwise as they are after it. -/
structure Place where
  root : Root
  fields : List Nat
  old : Bool
  deriving DecidableEq, Repr

inductive Observation where
  | value (place : Place) (ty : Ty)
  | isNull (place : Place)
  | same (left right : Place)
  deriving DecidableEq, Repr

/-- The comparison of two arrays or lists entry by entry. `observe` and `same` say when two entries are the same: there, argument 0
    is the entry of `left` and argument 1 the entry of `right` at the same position. With `anyOrder` the position does not matter,
    but how often an entry occurs does. -/
structure Items where
  left : Place
  right : Place
  observe : List Observation
  same : Expr
  anyOrder : Bool := false
  deriving Repr

/-- The expressions see the values of `observe`, followed by those of `items`. -/
structure Contract where
  params : List Kind
  returns : Option Kind
  observe : List Observation
  items : List Items := []
  requires : Expr
  ensures : Expr

def deref (i : Image) (heap : List Obj) : Value → List Nat → Option Value
  | v, [] => some v
  | .ref (some a), f :: fs => match i.load heap a f with
    | some v => deref i heap v fs
    | none => none
  | _, _ :: _ => none

/-- What an observation refers to: arguments, heap before and after the call, returned value. -/
structure View where
  args : List Value
  before : List Obj
  after : List Obj
  result : Option Value

def Place.at (i : Image) (v : View) (p : Place) : Option Value :=
  match (match p.root with | .arg n => v.args[n]? | .result => v.result) with
  | some start => deref i (if p.old then v.before else v.after) start p.fields
  | none => none

def toVal : Ty → Value → Option Val
  | .bool, .num (.i32 b) => if b = 0 then some (.bool false) else if b = 1 then some (.bool true) else none
  | .int32, .num (.i32 b) => some (.int32 b)
  | .int64, .num (.i64 b) => some (.int64 b)
  | .uint32, .num (.i32 b) => some (.uint32 b)
  | .uint64, .num (.i64 b) => some (.uint64 b)
  | _, _ => none

/-- A value of another type than `ty`. The expression semantics turns its use into an error. -/
def missing : Ty → Val
  | .bool => .int32 0
  | _ => .bool false

def Observation.read (i : Image) (v : View) : Observation → Val
  | .value p ty => ((p.at i v).bind (toVal ty)).getD (missing ty)
  | .isNull p => match p.at i v with
    | some (.ref a) => .bool a.isNone
    | _ => missing .bool
  | .same p q => match p.at i v, q.at i v with
    | some (.ref a), some (.ref b) => .bool (decide (a = b))
    | _, _ => missing .bool

/-- Two entries are the same if the expression has a value, and that value is `true`. -/
def Items.entries (i : Image) (v : View) (c : Items) (x y : Value) : Bool :=
  match eval (c.observe.map (·.read i { v with args := [x, y], result := none })) none c.same with
  | .ok (.bool b) => b
  | _ => false

/-- True for two null references, and for two arrays or lists of the same length whose entries are the same at every position. With
    `anyOrder`: of the same length, and every entry of `left` is the same as equally many entries of `left` and of `right`. If
    `entries` is an equivalence, that says that some order of `right` has the same entries as `left` at every position (`anyOrder_iff`). -/
def Items.read (i : Image) (v : View) (c : Items) : Val :=
  match c.left.at i v, c.right.at i v with
  | some (.ref none), some (.ref none) => .bool true
  | some (.ref none), some (.ref (some _)) | some (.ref (some _)), some (.ref none) => .bool false
  | some (.ref (some a)), some (.ref (some b)) =>
    match (if c.left.old then v.before else v.after)[a]?, (if c.right.old then v.before else v.after)[b]? with
    | some (.items _ _ xs), some (.items _ _ ys) => .bool (xs.length == ys.length &&
        if c.anyOrder then xs.all fun x => xs.countP (c.entries i v · x) == ys.countP (c.entries i v · x)
        else (xs.zip ys).all fun e => c.entries i v e.1 e.2)
    | _, _ => missing .bool
  | _, _ => missing .bool

/-- The values the expressions of a contract see. -/
def Contract.read (c : Contract) (i : Image) (v : View) : List Val :=
  c.observe.map (·.read i v) ++ c.items.map (·.read i v)

/-- The type in which a contract reads a slot. C# computes with a narrow integer as `int`. -/
def NumTy.ty : NumTy → Ty
  | .u32 => .uint32
  | .i64 => .int64
  | .u64 => .uint64
  | _ => .int32

def resultVal : Option Kind → Option Value → Option Val
  | some .bool, some v => toVal .bool v
  | some .int32, some v => toVal .int32 v
  | some .int64, some v => toVal .int64 v
  | some (.num t), some v => toVal t.ty v
  | _, _ => none

/-- The object can be what a reference of this class refers to. Its class can be a derived one that the assembly does not
    know, unless the class is sealed. -/
def Conforms (i : Image) (cls : Option Nat) (o : Obj) : Prop :=
  match cls.bind i.cls with
  | none => True
  | some c => ∃ exact types fields, o = .inst exact types fields ∧ (∀ b ∈ c.bases, b ∈ types) ∧
      (c.isSealed = true → exact = some c.token)

def Refers (i : Image) (heap : List Obj) (cls : Option Nat) (r : Option Nat) : Prop :=
  ∀ a, r = some a → ∃ o, heap[a]? = some o ∧ Conforms i cls o

def HasKind (i : Image) (heap : List Obj) : Kind → Value → Prop
  | .bool, v => v = .num (.i32 0) ∨ v = .num (.i32 1)
  | .int32, v => ∃ b, v = .num (.i32 b)
  | .int64, v => ∃ b, v = .num (.i64 b)
  | .num t, v => ∃ b, v = .num b ∧ wide b = t.wide ∧ t.slot.1 ≤ signed b ∧ signed b ≤ t.slot.2
  | .ref cls, v => ∃ r, v = .ref r ∧ Refers i heap cls r
  | .items list elem, v => ∃ r, v = .ref r ∧ ∀ a, r = some a → ∃ items, heap[a]? = some (.items list elem items)
  | .other, _ => True

def Static.Ok (i : Image) (heap : List Obj) : Static → Value → Prop
  | .cache m bound, v => ∃ r, v = .ref r ∧ ∀ a, r = some a → ∃ t, heap[a]? = some (.delegate t m) ∧
      t.isSome = bound ∧ Refers i heap none t
  | .instance cls, v => ∃ a, v = .ref (some a) ∧ Refers i heap (some cls) (some a)

/-- What holds for every heap of a running program. An object has a value for every field of the table; for a field its class
    does not have, the value means nothing and is never read. -/
structure World.Ok (i : Image) (w : World) : Prop where
  fields : ∀ (a : Nat) (exact : Option Nat) (types : List Nat) (values : Nat → Value), w.heap[a]? = some (.inst exact types values) →
    ∀ f ∈ i.fields, HasKind i w.heap f.kind (values f.token)
  /-- `Array.MaxLength`: the runtime makes no longer array (`CORINFO_Array_MaxLength`), and a list keeps its entries in one. -/
  arrays : ∀ (a : Nat) (list : Bool) (elem : Kind) (items : List Value), w.heap[a]? = some (.items list elem items) →
    items.length ≤ 0x7FFFFFC7 ∧ ∀ v ∈ items, HasKind i w.heap elem v
  statics : ∀ (t : Nat) (s : Static), assoc i.statics t = some s → s.Ok i w.heap (w.statics t)

inductive ArgsOk (i : Image) (heap : List Obj) : List Kind → List Value → Prop where
  | nil : ArgsOk i heap [] []
  | cons {k v ks vs} : HasKind i heap k v → ArgsOk i heap ks vs → ArgsOk i heap (k :: ks) (v :: vs)

/-- Total correctness: from every admissible start the method returns, and the postcondition holds. -/
def Holds (c : Contract) (p : Program) : Prop :=
  ∀ (args : List Value) (w : World), w.Ok p.image → ArgsOk p.image w.heap c.params args →
    ((p.image.method p.image.entry).any (!·.isStatic) = true → args.head? ≠ some (.ref none)) →
    Selvage.Holds (c.read p.image ⟨args, w.heap, w.heap, none⟩) none c.requires →
    ∃ frame fuel v w', enter p p.image.entry args = some frame ∧ run p fuel frame w = .returned v w' ∧
      Selvage.Holds (c.read p.image ⟨args, w.heap, w'.heap, v⟩) (resultVal c.returns v) c.ensures

/-- The required type of a rule about a program: the bodies decode within the profile, every path of every method is valid
    code, the method has the types of the contract, and it satisfies the contract. -/
def Contract.Obligation (c : Contract) (body : Image) : Prop :=
  ∃ p, load body = some p ∧ p.valid = true ∧
    (body.method body.entry).any (fun m => m.params == c.params && m.returns == c.returns) = true ∧ Holds c p

end Selvage.Program
