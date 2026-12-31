import Selvage.Program.Terms

/-!
# Symbolic execution of a program (ADR-05)

`conditions` runs a program on an unknown start and yields the statements that are left to show. Every
instruction follows `exec`; a condition the constants do not decide splits the run in two. It is a function in Lean, not
a tactic: `Sound.lean` proves it once for all programs, so the size of a proof does not grow with the
number of instructions.

Two references that existed before the call may be the same object. The run splits on that where it matters: when a field is
read that was written through another reference.
-/

namespace Selvage.Program
open Selvage

inductive SVal where
  | i32 (t : Term)
  | i64 (t : Term)
  | null
  | loc (l : Loc)
  | new (index : Nat)
  | code (method : Nat)
  /-- The length of an array before `conv.i4`. -/
  | size (t : Term)
  /-- A slot whose value does not matter. No instruction uses it; a store replaces it. -/
  | junk (slot : Nat)
  deriving DecidableEq, Repr

def Loc.fixed : Loc → Bool
  | .arg _ | .static _ | .target _ => true
  | .field l _ => l.fixed
  | .item _ => false

/-- The term does not depend on the position. -/
def Term.fixed : Term → Bool
  | .lit _ | .arg _ | .tt | .ff | .same => true
  | .index | .item _ | .tally | .count _ _ => false
  | .field l _ | .addr l | .len l => l.fixed
  | .wrap32 a | .wrap64 a | .uns32 a | .uns64 a | .flag a | .not a | .div a _ | .mod a _ => a.fixed
  | .quot a b | .band a b | .add a b | .sub a b | .mul a b | .eq a b | .lt a b | .le a b | .iff a b | .and a b | .or a b => a.fixed && b.fixed
  | .ite a b c => a.fixed && b.fixed && c.fixed

def SVal.fixed : SVal → Bool
  | .i32 t | .i64 t => t.fixed
  | .null => true
  | .loc l => l.fixed
  | _ => false

/-- The value does not depend on the position. -/
def SVal.steady : SVal → Bool
  | .new _ | .code _ => true
  | v => v.fixed

inductive SObj where
  | inst (cls : Class) (fields : List (Nat × SVal))
  | delegate (target : SVal) (method : Nat)
  | comparer (target : SVal) (method : Nat)
  deriving DecidableEq, Repr

/-- `news`: objects made during the run. `writes`: stores to objects from before, the latest first.
    `path`: what is known on this path. `reads`: fields of old objects used so far.
    `rule`: the comparison the run is about, for the calls that decide it. -/
structure SWorld where
  news : List SObj
  writes : List (Loc × Nat × SVal)
  statics : List (Nat × SVal)
  path : List (Term × Bool)
  reads : List (Loc × Nat)
  rule : Option Compared
  deriving Repr

/-- Nothing was made or changed on the way. -/
def SWorld.pure (w : SWorld) : Bool := w.news.isEmpty && w.writes.isEmpty && w.statics.isEmpty

def SObj.steady : SObj → Bool
  | .inst _ fields => fields.all (·.2.steady)
  | .delegate t _ | .comparer t _ => t.steady

/-- No object from before was changed, and nothing depends on the position. -/
def SWorld.steady (w : SWorld) : Bool := w.writes.isEmpty && w.news.all (·.steady) && w.statics.all (·.2.steady)

structure SFrame where
  method : Method
  code : Code
  args : List SVal
  locals : List SVal
  stack : List SVal
  pc : Nat

def lookup : List (Term × Bool) → Term → Option Bool
  | [], _ => none
  | (p, b) :: rest, q => if p = q then some b else lookup rest q

/-- Enters what follows from `p` having this truth value. -/
def learn (path : List (Term × Bool)) : Term → Bool → List (Term × Bool)
  | .not p, b => learn path p !b
  | .and p q, true => learn (learn path p true) q true
  | .or p q, false => learn (learn path p false) q false
  | p, b => (p, b) :: path

/-- Goes on with the truth value of `p`, on both paths if it is not known. -/
def branch (p : Term) (w : SWorld) (k : Bool → SWorld → VC) : VC :=
  match p with
  | .tt => k true w
  | .ff => k false w
  | .not q => match lookup w.path q with
    | some b => k (!b) w
    | none => .fork q (k false { w with path := learn w.path q true }) (k true { w with path := learn w.path q false })
  | p => match lookup w.path p with
    | some b => k b w
    | none => .fork p (k true { w with path := learn w.path p true }) (k false { w with path := learn w.path p false })

def need (p : Term) (rest : VC) : VC := if p = .tt then rest else .need p rest

/-! ## Values -/

def isNull (l : Loc) : Term := .eq (.addr l) (.lit (-1))

/-- The condition under which `brfalse` jumps. -/
def zeroTerm : SVal → Option Term
  | .i32 t | .i64 t => some (t.mkEq (.lit 0))
  | .null => some .tt
  | .new _ => some .ff
  | .loc l => some (isNull l)
  | .code _ | .size _ | .junk _ => none

/-- Identity of references. -/
def sameTerm : SVal → SVal → Option Term
  | .null, .null => some .tt
  | .null, .loc l | .loc l, .null => some (isNull l)
  | .null, .new _ | .new _, .null | .loc _, .new _ | .new _, .loc _ => some .ff
  | .new m, .new n => some (if m = n then .tt else .ff)
  | .loc l, .loc l' => some (Term.mkEq (.addr l) (.addr l'))
  | _, _ => none

def orderTerm (c : Cil.Cond) (a b : Term) : Term :=
  match c with
  | .eq => a.mkEq b
  | .ne => (a.mkEq b).mkNot
  | .lt => a.mkLt b
  | .le => a.mkLe b
  | .gt => b.mkLt a
  | .ge => b.mkLe a

def compareTerm (c : Cil.Cond) : SVal → SVal → Option Term
  | .i32 a, .i32 b | .i64 a, .i64 b => some (orderTerm c a b)
  | a, b => match c with
    | .eq => sameTerm a b
    | .ne => (sameTerm a b).map Term.mkNot
    | _ => none

def orderUn (c : UCond) (a b : Term) : Term :=
  match c with
  | .lt => a.mkLt b
  | .le => a.mkLe b
  | .gt => b.mkLt a
  | .ge => b.mkLe a

def compareUnTerm (c : UCond) : SVal → SVal → Option Term
  | .i32 a, .i32 b => some (orderUn c a.mkUns32 b.mkUns32)
  | .i64 a, .i64 b => some (orderUn c a.mkUns64 b.mkUns64)
  | .loc l, .null => if c = .gt then some (.not (isNull l)) else none
  | .new _, .null => if c = .gt then some .tt else none
  | .null, .null => if c = .gt then some .ff else none
  | _, _ => none

def logic (op : Cil.BinOp) (p q : Term) : Option Term :=
  match op with
  | .and => some (p.mkAnd q)
  | .or => some (p.mkOr q)
  | .xor => some (Term.not (.iff p q))
  | _ => none

def bitTerm (op : Cil.BinOp) (a b : Term) : Option Term :=
  match op with
  | .and => some (a.mkBand b)
  | .or => some (a.mkBor b)
  | .xor => some (a.mkBxor b)
  | _ => none

/-- Two truth values stay truth values under `&`, `|` and `^`; every other operand is a number. -/
def flagTerm (op : Cil.BinOp) (a b : Term) : Option Term :=
  match a.asFlag, b.asFlag with
  | some p, some q => logic op p q
  | _, _ => none

def binopVC (op : Cil.BinOp) (a b : SVal) (k : SVal → VC) : VC :=
  match op, a, b with
  | .add, .i32 a, .i32 b => k (.i32 (a.mkAdd b).mkWrap32)
  | .add, .i64 a, .i64 b => k (.i64 (a.mkAdd b).mkWrap64)
  | .sub, .i32 a, .i32 b => k (.i32 (a.mkSub b).mkWrap32)
  | .sub, .i64 a, .i64 b => k (.i64 (a.mkSub b).mkWrap64)
  | .mul, .i32 a, .i32 b => k (.i32 (a.mkMul b).mkWrap32)
  | .mul, .i64 a, .i64 b => k (.i64 (a.mkMul b).mkWrap64)
  | .addOvf, .i32 a, .i32 b => need (a.mkAdd b).fits32 (k (.i32 (a.mkAdd b)))
  | .addOvf, .i64 a, .i64 b => need (a.mkAdd b).fits64 (k (.i64 (a.mkAdd b)))
  | .subOvf, .i32 a, .i32 b => need (a.mkSub b).fits32 (k (.i32 (a.mkSub b)))
  | .subOvf, .i64 a, .i64 b => need (a.mkSub b).fits64 (k (.i64 (a.mkSub b)))
  | .mulOvf, .i32 a, .i32 b => need (a.mkMul b).fits32 (k (.i32 (a.mkMul b)))
  | .mulOvf, .i64 a, .i64 b => need (a.mkMul b).fits64 (k (.i64 (a.mkMul b)))
  | .ceq, a, b => match compareTerm .eq a b with
    | some p => k (.i32 p.mkFlag)
    | none => .fail
  | .cgt, .i32 a, .i32 b | .cgt, .i64 a, .i64 b => k (.i32 (b.mkLt a).mkFlag)
  | .clt, .i32 a, .i32 b | .clt, .i64 a, .i64 b => k (.i32 (a.mkLt b).mkFlag)
  | op, .i32 a, .i32 b => match flagTerm op a b with
    | some r => k (.i32 r.mkFlag)
    | none => match bitTerm op a b with
      | some r => k (.i32 r)
      | none => .fail
  | op, .i64 a, .i64 b => match bitTerm op a b with
    | some r => k (.i64 r)
    | none => .fail
  | _, _, _ => .fail

/-! ### Integers of every width and sign -/

/-- A number on the stack: its width, and its signed reading. -/
def SVal.num : SVal → Option (Bool × Term)
  | .i32 t => some (false, t)
  | .i64 t => some (true, t)
  | _ => none

def Term.unsigned (wide : Bool) (t : Term) : Term := if wide then t.mkUns64 else t.mkUns32
def Term.low (wide : Bool) (t : Term) : SVal := if wide then .i64 t.mkWrap64 else .i32 t.mkWrap32
def Term.fits (wide : Bool) (t : Term) : Term := if wide then t.fits64 else t.fits32

/-- The condition under which the operation yields a value, and the exact value. -/
def numTerm (op : NumOp) (wide : Bool) (a b : Term) : Term × Term :=
  let ua := a.unsigned wide
  let ub := b.unsigned wide
  let within (t : Term) : Term × Term := ((Term.mkLe (.lit 0) t).mkAnd (Term.mkLt t (.lit (if wide then 18446744073709551616 else 4294967296))), t)
  match op with
  | .addOvfUn => within (ua.mkAdd ub)
  | .subOvfUn => within (ua.mkSub ub)
  | .mulOvfUn => within (ua.mkMul ub)
  | .div => ((b.mkEq (.lit 0)).mkNot.mkAnd ((a.mkQuot b).fits wide), a.mkQuot b)
  | .divUn => ((ub.mkEq (.lit 0)).mkNot, ua.mkQuot ub)
  | .rem => ((b.mkEq (.lit 0)).mkNot.mkAnd ((a.mkQuot b).fits wide), a.mkRem b)
  | .remUn => ((ub.mkEq (.lit 0)).mkNot, ua.mkRem ub)

def shiftTerm (op : Shift) (wide : Bool) (a : Term) (n : Nat) : Term :=
  match op with
  | .shl => a.mkMul (.lit (2 ^ n))
  | .shr => a.mkDiv (2 ^ n)
  | .shrUn => (a.unsigned wide).mkDiv (2 ^ n)

/-- Goes on for each amount from `n` on, `left` of them; every other amount fails. -/
def amountVC (t : Term) (n left : Nat) (w : SWorld) (k : Nat → SWorld → VC) : VC :=
  match left with
  | 0 => .fail
  | left + 1 => branch (t.mkEq (.lit n)) w fun b w => if b then k n w else amountVC t (n + 1) left w k

def convertTerm (to : NumTy) (wide : Bool) (a : Term) : Term := (if to = .u64 then a.unsigned wide else a).mkWrapTo to

/-- When a slot of this type can hold the value; `none` if it never can. -/
def acceptTerm : Kind → SVal → Option Term
  | .bool, .i32 t => some (match t.asFlag with
    | some _ => .tt
    | none => .or (.eq t (.lit 0)) (.eq t (.lit 1)))
  | .int32, .i32 _ => some .tt
  | .int64, .i64 _ => some .tt
  | .num t, .i32 u => if t.wide then none else some (if t.slot = NumTy.slot .i32 ∨ u.within t.slot.1 t.slot.2 then .tt else u.between t.slot)
  | .num t, .i64 _ => if t.wide then some .tt else none
  | .ref _, .null | .ref _, .loc _ | .ref _, .new _ => some .tt
  | .items _ _, .null | .items _ _, .loc _ => some .tt
  | _, _ => none

def acceptAllTerm : List Kind → List SVal → Option Term
  | [], [] => some .tt
  | k :: ks, v :: vs => match acceptTerm k v, acceptAllTerm ks vs with
    | some p, some q => some (p.mkAnd q)
    | _, _ => none
  | _, _ => none

def szero : Kind → SVal
  | .bool | .int32 => .i32 (.lit 0)
  | .int64 => .i64 (.lit 0)
  | .num t => if t.wide then .i64 (.lit 0) else .i32 (.lit 0)
  | .ref _ | .items _ _ => .null
  | .other => .code 0

/-! ## Objects -/

section
variable (i : Image) (params : List Kind)

/-- The type of the entries of an array or a list from before the call, with `true` for a list. -/
def locItems : Loc → Option (Bool × Kind)
  | .arg n => match params[n]? with
    | some (.items l k) => some (l, k)
    | _ => none
  | .field _ f => match i.field f with
    | some ⟨_, _, .items l k⟩ => some (l, k)
    | _ => none
  | _ => none

/-- The declared class of a reference from before the call. -/
def locClass : Loc → Option Nat
  | .arg n => match params[n]? with
    | some (.ref c) => c
    | _ => none
  | .field _ f => match i.field f with
    | some ⟨_, _, .ref c⟩ => c
    | _ => none
  | .static t => match assoc i.statics t with
    | some (.instance c) => some c
    | _ => none
  | .target _ => none
  | .item l => match locItems i params l with
    | some (_, .ref c) => c
    | _ => none

/-- The same field of the same object has one value. -/
def congruence (reads : List (Loc × Nat)) (l : Loc) (f : Nat) (x : Loc → Term) : Term :=
  match reads with
  | [] => .tt
  | (l', f') :: rest =>
    if f' = f ∧ l' ≠ l then ((Term.eq (.addr l) (.addr l')).mkNot.mkOr (.eq (x l) (x l'))).mkAnd (congruence rest l f x)
    else congruence rest l f x

/-- Emit each pair of alias conditions once, when the second location is first read.
Only entry-heap reads are recorded here. Writes are still resolved by readOld. -/
def priorReads (w : SWorld) (l : Loc) (f : Nat) : List (Loc × Nat) :=
  if w.reads.contains (l, f) then [] else w.reads

/-- The value a field had before the call. -/
def readBase (l : Loc) (f : Field) (w : SWorld) (k : SVal → SWorld → VC) : VC :=
  let w' := if w.reads.contains (l, f.token) then w else { w with reads := (l, f.token) :: w.reads }
  let same := congruence (priorReads w l f.token) l f.token
  match f.kind with
  | .bool => .assume (same (.field · f.token)) (.assume (.and (.le (.lit 0) (.field l f.token)) (.le (.field l f.token) (.lit 1)))
      (k (.i32 (.flag (.eq (.field l f.token) (.lit 1)))) w'))
  | .int32 => .assume (same (.field · f.token)) (.assume (Term.fits32 (.field l f.token)) (k (.i32 (.field l f.token)) w'))
  | .int64 => .assume (same (.field · f.token)) (.assume (Term.fits64 (.field l f.token)) (k (.i64 (.field l f.token)) w'))
  | .num t => .assume (same (.field · f.token)) (.assume (Term.between (.field l f.token) t.slot)
      (k (if t.wide then .i64 (.field l f.token) else .i32 (.field l f.token)) w'))
  | .ref _ | .items _ _ => .assume (same fun l => .addr (.field l f.token)) (.assume (.le (.lit (-1)) (.addr (.field l f.token))) (k (.loc (.field l f.token)) w'))
  | .other => .fail

/-- The value after these stores. -/
def readOld (l : Loc) (f : Field) (writes : List (Loc × Nat × SVal)) (w : SWorld) (k : SVal → SWorld → VC) : VC :=
  match writes with
  | [] => readBase l f w k
  | (l', f', v) :: rest =>
    if f' = f.token then
      if l' = l then k v w
      else branch (.eq (.addr l') (.addr l)) w fun b w => if b then k v w else readOld l f rest w k
    else readOld l f rest w k

/-- The object of a reference from before the call is of this class; `Term.field` with the token of a class, see `Env.slot`. -/
def ofClass (l : Loc) (cls : Nat) : Term := .eq (.field l cls) (.lit 1)

/-- The class of the reference `l`, declared as `c`, has the fields of `owner`: by its declaration, or because the run has tested it. -/
def hasFieldsOf (w : SWorld) (l : Loc) (c : Class) (owner : Nat) : Bool :=
  c.bases.contains owner || ((i.field owner).isNone && lookup w.path (ofClass l owner) == some true)

/-- `isinst`: the reference itself if the object is of this class, otherwise null. -/
def isinstVC (v : SVal) (cls : Nat) (w : SWorld) (k : SVal → SWorld → VC) : VC :=
  match v with
  | .null => k .null w
  | .new n => match w.news[n]? with
    | some (.inst c _) => k (if c.bases.contains cls then .new n else .null) w
    | _ => .fail
  | .loc l => match (locClass i params l).bind i.cls with
    | some c => if c.bases.contains cls then k (.loc l) w
      else if (i.field cls).isNone then
        branch (isNull l) w fun b w => if b then k .null w else
          branch (ofClass l cls) w fun b w => k (if b then .loc l else .null) w
      else .fail
    | none => .fail
  | _ => .fail

/-- `castclass`: what `isinst` leaves, and it is null only for a null reference. -/
def castVC (v : SVal) (cls : Nat) (w : SWorld) (k : SVal → SWorld → VC) : VC :=
  isinstVC i params v cls w fun u w => match u, v with
    | .null, .null => k .null w
    | .null, .loc l => need (isNull l) (k .null w)
    | .null, _ => .fail
    | u, _ => k u w

/-- Reads a field, before the call with `old`; goes on with `none` for a null reference. -/
def loadVC (v : SVal) (f : Nat) (old : Bool) (w : SWorld) (k : Option SVal → SWorld → VC) : VC :=
  match i.field f with
  | none => .fail
  | some fd => match v with
    | .null => k none w
    | .new n => if old then .fail else match w.news[n]? with
      | some (.inst c fields) => if c.bases.contains fd.owner then k (some ((assoc fields f).getD (szero fd.kind))) w else .fail
      | _ => .fail
    | .loc l => match (locClass i params l).bind i.cls with
      | some c => if hasFieldsOf i w l c fd.owner then
          branch (isNull l) w fun b w => if b then k none w else readOld l fd (if old then [] else w.writes) w fun v w => k (some v) w
        else .fail
      | none => .fail
    | _ => .fail

def storeVC (target : SVal) (f : Nat) (v : SVal) (w : SWorld) (k : SWorld → VC) : VC :=
  match i.field f with
  | none => .fail
  | some fd => match acceptTerm fd.kind v with
    | none => .fail
    | some ok => need ok (match target with
      | .new n => match w.news[n]? with
        | some (.inst c fields) => if c.bases.contains fd.owner then k { w with news := w.news.set n (.inst c ((f, v) :: fields)) } else .fail
        | _ => .fail
      | .loc l => match (locClass i params l).bind i.cls with
        | some c => if hasFieldsOf i w l c fd.owner then
            branch (isNull l) w fun b w => if b then .fail else k { w with writes := (l, f, v) :: w.writes }
          else .fail
        | none => .fail
      | _ => .fail)

/-! ## Instructions -/

def spop (n : Nat) (stack : List SVal) : Option (List SVal × List SVal) :=
  if n ≤ stack.length then some ((stack.take n).reverse, stack.drop n) else none

variable (p : Program)

def enterVC (t : Nat) (args : List SVal) (k : SFrame → VC) : VC :=
  match p.image.method t, assoc p.codes t with
  | some m, some c => match acceptAllTerm m.params args with
    | some ok => need ok (k ⟨m, c, args, m.locals.map szero, [], 0⟩)
    | none => .fail
  | _, _ => .fail

/-- The method a virtual call on this object runs. -/
def dispatchTo (m : Method) (w : SWorld) (this : SVal) : Option Nat :=
  if m.isVirtual then
    match this with
    | .new n => match w.news[n]? with
      | some (.inst c _) => p.image.target c.token m.token
      | _ => none
    | .loc l => match (locClass p.image params l).bind p.image.cls with
      | some c => if c.isSealed then p.image.target c.token m.token else none
      | none => none
    | _ => none
  else some m.token

/-- Goes on for an object, fails for null. -/
def nonNull (v : SVal) (w : SWorld) (k : SWorld → VC) : VC :=
  match v with
  | .new _ => k w
  | .loc l => branch (isNull l) w fun b w => if b then .fail else k w
  | _ => .fail

/-- The method and the object of a delegate that is not null. -/
def delegateOf (w : SWorld) : SVal → Option (Nat × Option SVal)
  | .new n => match w.news[n]? with
    | some (.delegate .null m) => some (m, none)
    | some (.delegate (.new o) m) => some (m, some (.new o))
    | some (.delegate (.loc l) m) => some (m, some (.loc l))
    | _ => none
  | .loc (.static t) => match assoc p.image.statics t with
    | some (.cache m bound) => some (m, if bound then some (.loc (.target t)) else none)
    | _ => none
  | _ => none

/-- Tests one target of a `switch` after the other. -/
def switchVC (t : Term) (n : Nat) (targets : List Nat) (next : Nat) (w : SWorld) (k : Nat → SWorld → VC) : VC :=
  match targets with
  | [] => k next w
  | target :: rest => branch (t.mkEq (.lit n)) w fun b w => if b then k target w else switchVC t (n + 1) rest next w k

/-- `Array.MaxLength`. -/
def lengthTerm (l : Loc) : Term := .and (.le (.lit 0) (.len l)) (.le (.len l) (.lit 0x7FFFFFC7))

/-- The entry at the current position, with what its type says about it. -/
def itemValue (l : Loc) : Kind → Option (SVal × Term)
  | .int32 => some (.i32 (.item l), Term.fits32 (.item l))
  | .int64 => some (.i64 (.item l), Term.fits64 (.item l))
  | .ref _ => some (.loc (.item l), .le (.lit (-1)) (.addr (.item l)))
  | _ => none

/-- Reads an entry. The index has to be the current position of a loop. -/
def elementVC (list : Bool) (k : Kind) (stack : List SVal) (w : SWorld) (goOn : SVal → List SVal → SWorld → VC) : VC :=
  match stack with
  | .i32 .index :: .loc l :: s => match locItems p.image params l with
    | some (l', e) => match itemValue l e with
      | some (v, known) => match (if l' = list then acceptTerm k v else none) with
        | some .tt => nonNull (.loc l) w fun w => .need (.lt .index (.len l)) (.assume known (goOn v s w))
        | _ => .fail
      | none => .fail
    | none => .fail
  | _ => .fail

/-- The value along these fields, `none` if a reference on the way is null. -/
def derefVC (old : Bool) : SVal → List Nat → SWorld → (Option SVal → SWorld → VC) → VC
  | v, [], w, k => k (some v) w
  | v, f :: fs, w, k => loadVC p.image params v f old w fun r w => match r with
    | some v => derefVC old v fs w k
    | none => k none w

def placeVC (args : List SVal) (result : Option SVal) (q : Place) (w : SWorld) (k : Option SVal → SWorld → VC) : VC :=
  match (match q.root with | .arg n => args[n]? | .result => result) with
  | some start => match q.old, start with
    | true, .new _ => .fail
    | _, _ => derefVC params p q.old start q.fields w k
  | none => k none w

def valueTerm : Ty → SVal → Option Term
  | .bool, .i32 t => t.asFlag
  | .int32, .i32 t => some t
  | .int64, .i64 t => some t
  | .uint32, .i32 t => some t.mkUns32
  | .uint64, .i64 t => some t.mkUns64
  | _, _ => none

def observeVC (args : List SVal) (result : Option SVal) (w : SWorld) (k : Ty × Option Term → SWorld → VC) : Observation → VC
  | .value q ty => placeVC params p args result q w fun v w => match v with
    | none => k (ty, none) w
    | some v => match valueTerm ty v with
      | some t => k (ty, some t) w
      | none => .fail
  | .isNull q => placeVC params p args result q w fun v w => match v with
    | none => k (.bool, none) w
    | some v => match sameTerm v .null with
      | some t => k (.bool, some t) w
      | none => .fail
  | .same q r => placeVC params p args result q w fun v w => placeVC params p args result r w fun u w => match v, u with
    | some v, some u => match sameTerm v u with
      | some t => k (.bool, some t) w
      | none => .fail
    | none, some u => match sameTerm u u with
      | some _ => k (.bool, none) w
      | none => .fail
    | _, none => k (.bool, none) w

def observeAll (args : List SVal) (result : Option SVal) : List Observation → SWorld → (List (Ty × Option Term) → SWorld → VC) → VC
  | [], w, k => k [] w
  | o :: rest, w, k => observeVC params p args result w (fun t w => observeAll args result rest w fun ts w => k (t :: ts) w) o

/-- Type, condition under which the expression has a value, and the value. -/
def translate (env : List (Ty × Option Term)) (result : Option (Ty × Term)) : Expr → Option (Ty × Term × Term)
  | .const (.bool b) => some (.bool, .tt, if b then .tt else .ff)
  | .const (.int32 b) => some (.int32, .tt, .lit b.toInt)
  | .const (.int64 b) => some (.int64, .tt, .lit b.toInt)
  | .const (.uint32 b) => some (.uint32, .tt, .lit b.toNat)
  | .const (.uint64 b) => some (.uint64, .tt, .lit b.toNat)
  | .param n ty => match env[n]? with
    | some (ty', some t) => if ty' = ty then some (ty, .tt, t) else none
    | some (ty', none) => if ty' = ty then some (ty, .ff, .ff) else none
    | none => none
  | .result ty => match result with
    | some (ty', t) => if ty' = ty then some (ty, .tt, t) else none
    | none => none
  | .widen e => match translate env result e with
    | some (.int32, d, v) | some (.uint32, d, v) => some (.int64, d, v)
    | _ => none
  | .widenUn e => match translate env result e with
    | some (.uint32, d, v) => some (.uint64, d, v)
    | _ => none
  | .unary .not _ e => match translate env result e with
    | some (.bool, d, v) => some (.bool, d, v.mkNot)
    | _ => none
  | .unary .neg c e => match translate env result e with
    | some (.uint32, _, _) | some (.uint64, _, _) | none => none
    | some (ty, d, v) => arith c ty d (Term.mkSub (.lit 0) v)
  | .cond c a b => match translate env result c, translate env result a, translate env result b with
    | some (.bool, dc, vc), some (ta, da, va), some (tb, db, vb) =>
      if ta = tb then
        some (ta, dc.mkAnd (Term.mkChoice vc da db),
          if ta = .bool then Term.mkChoice vc va vb else .ite vc va vb)
      else none
    | _, _, _ => none
  | .binary op c a b => match translate env result a, translate env result b with
    | some (ta, da, va), some (tb, db, vb) =>
      if ta = tb then
        match op, ta with
        | .and, .bool => some (.bool, da.mkAnd (va.mkNot.mkOr db), va.mkAnd vb)
        | .or, .bool => some (.bool, da.mkAnd (va.mkOr db), va.mkOr vb)
        | .eq, .bool => some (.bool, da.mkAnd db, .iff va vb)
        | .ne, .bool => some (.bool, da.mkAnd db, .not (.iff va vb))
        | _, .bool => none
        | .add, ty => arith c ty (da.mkAnd db) (va.mkAdd vb)
        | .sub, ty => arith c ty (da.mkAnd db) (va.mkSub vb)
        | .mul, ty => arith c ty (da.mkAnd db) (va.mkMul vb)
        | .div, ty => arith true ty ((da.mkAnd db).mkAnd (vb.mkEq (.lit 0)).mkNot) (va.mkQuot vb)
        | .rem, ty => match arith true ty ((da.mkAnd db).mkAnd (vb.mkEq (.lit 0)).mkNot) (va.mkQuot vb) with
          | some (_, d, _) => arith true ty d (va.mkRem vb)
          | none => none
        | .bitAnd, ty => arith true ty (da.mkAnd db) (va.mkBand vb)
        | .bitOr, ty => arith true ty (da.mkAnd db) (va.mkBor vb)
        | .bitXor, ty => arith true ty (da.mkAnd db) (va.mkBxor vb)
        | .eq, _ => some (.bool, da.mkAnd db, va.mkEq vb)
        | .ne, _ => some (.bool, da.mkAnd db, (va.mkEq vb).mkNot)
        | .lt, _ => some (.bool, da.mkAnd db, va.mkLt vb)
        | .le, _ => some (.bool, da.mkAnd db, va.mkLe vb)
        | .gt, _ => some (.bool, da.mkAnd db, vb.mkLt va)
        | .ge, _ => some (.bool, da.mkAnd db, vb.mkLe va)
        | .and, _ | .or, _ => none
      else none
    | _, _ => none
where
  arith (c : Bool) (ty : Ty) (d t : Term) : Option (Ty × Term × Term) :=
    match ty with
    | .bool => none
    | .int32 => some (if c then (.int32, d.mkAnd t.fits32, t) else (.int32, d, t.mkWrap32))
    | .int64 => some (if c then (.int64, d.mkAnd t.fits64, t) else (.int64, d, t.mkWrap64))
    | .uint32 => some (if c then (.uint32, d.mkAnd t.fitsU32, t) else (.uint32, d, t.mkUns32))
    | .uint64 => some (if c then (.uint64, d.mkAnd t.fitsU64, t) else (.uint64, d, t.mkUns64))

/-! ## Entries of arrays and lists -/

/-- Whether these two values are the same in the sense of the comparison. -/
def sameVC (it : Items) (x y : SVal) (w : SWorld) (k : Term → SWorld → VC) : VC :=
  observeAll params p [x, y] none it.observe w fun env w => match translate env none it.same with
    | some (.bool, d, v) => k (d.mkAnd v) w
    | _ => .fail

/-- The entries at the current position, and whether they are the same. -/
def entriesVC (it : Items) (la lb : Loc) (w : SWorld) (k : SVal → SVal → Term → SWorld → VC) : VC :=
  match locItems p.image params la, locItems p.image params lb with
  | some (_, ka), some (_, kb) => match itemValue la ka, itemValue lb kb with
    | some (x, hx), some (y, hy) => .assume hx (.assume hy (sameVC params p it x y w (k x y)))
    | _, _ => .fail
  | _, _ => .fail

/-- Every field on the way is one the model describes, so that the place reads the same in every later heap without changes. -/
def Place.plain (i : Image) (q : Place) : Bool := q.fields.all fun f => (i.field f).all (·.kind != .other)
def Observation.plain (i : Image) : Observation → Bool
  | .value q _ | .isNull q => q.plain i
  | .same q r => q.plain i && r.plain i
def Items.plain (i : Image) (it : Items) : Bool := it.observe.all (·.plain i)

/-- The comparison yields `true` on the start. -/
def sameTrue : Term := .eq .same (.lit 1)

/-- The method and the object of a comparer made during the run. -/
def comparerOf (w : SWorld) : SVal → Option (Nat × Option SVal)
  | .new n => match w.news[n]? with
    | some (.comparer .null m) => some (m, none)
    | some (.comparer (.new o) m) => some (m, some (.new o))
    | some (.comparer (.loc l) m) => some (m, some (.loc l))
    | _ => none
  | _ => none

/-- `SequenceEqual` on the two parameters the rule compares: at every position the comparer returns what the rule says,
    and leaves the world as it was. Then the result is that of the rule. -/
def sequenceVC (stack : List SVal) (w : SWorld) (each : SFrame → SWorld → (Option SVal → SWorld → VC) → VC)
    (goOn : List SVal → SWorld → VC) : VC :=
  match stack, w.rule with
  | c :: .loc lb :: .loc la :: s, some r => match comparerOf w c with
    | some (m, target) =>
      if la = .arg r.left ∧ lb = .arg r.right ∧ r.items.anyOrder = false ∧ r.items.plain p.image = true ∧ w.steady = true ∧
          (target.all (·.steady)) = true ∧ (p.image.method m).any (·.returns == some .bool) = true then
        nonNull (.loc la) w fun w => nonNull (.loc lb) w fun w =>
          .all (entriesVC params p r.items la lb { w with path := [] } fun x y t w' =>
            enterVC p m (target.toList ++ [x, y]) fun f => each f w' fun v w'' =>
              if w''.news = w.news ∧ w''.writes = w.writes ∧ w''.statics = w.statics then match v with
                | some (.i32 u) => match u.asFlag with
                  | some q => .done (.iff q t)
                  | none => .fail
                | _ => .fail
              else .fail)
            (goOn (.i32 (.flag sameTrue) :: s) w)
      else .fail
    | none => .fail
  | _, _ => .fail

/-- `0 ≤ count ≤ Array.MaxLength`. -/
def countTerm (l l' : Loc) : Term := .and (.le (.lit 0) (.count l l')) (.le (.count l l') (.lit 0x7FFFFFC7))

/-- The call of a method that is proven to count, for the current entry of the left parameter. -/
def countVC (m : Method) (stack : List SVal) (w : SWorld) (goOn : List SVal → SWorld → VC) : VC :=
  match stack, w.rule, m.params with
  | x :: .loc l :: s, some r, [.items b k, kx] =>
    match locItems p.image params (.arg r.left) with
    | some (_, kl) =>
      if locItems p.image params l = some (b, k) ∧ kx = kl ∧ w.pure = true ∧ (itemValue (.arg r.left) kl).map (·.1) = some x then
        nonNull (.loc l) w fun w => .need (.lt .index (.len (.arg r.left)))
          (.assume (countTerm l (.arg r.left)) (goOn (.i32 (.count l (.arg r.left)) :: s) w))
      else .fail
    | none => .fail
  | _, _, _ => .fail

def isCounter (w : SWorld) (t : Nat) : Bool := w.rule.any (·.counters.contains t)

def execVC (f : SFrame) (w : SWorld) (next : Nat) (instr : Instr) (goOn : SFrame → SWorld → VC)
    (call : SFrame → SWorld → SFrame → Option SVal → VC) (ret : Option SVal → SWorld → VC)
    (each : SFrame → SWorld → (Option SVal → SWorld → VC) → VC) : VC :=
  let go (pc : Nat) (stack : List SVal) (w : SWorld) : VC := goOn { f with pc := pc, stack := stack } w
  match instr with
  | .core i => match i, f.stack with
    | .nop, s => go next s w
    | .ldarg n, s => match f.args[n]? with
      | some v => go next (v :: s) w
      | none => .fail
    | .ldcI4 v, s => go next (.i32 (.lit v.toInt) :: s) w
    | .ldcI8 v, s => go next (.i64 (.lit v.toInt) :: s) w
    | .dup, v :: s => go next (v :: v :: s) w
    | .pop, _ :: s => go next s w
    | .convI8, .i32 a :: s => go next (.i64 a :: s) w
    | .convI8, .i64 a :: s => go next (.i64 a :: s) w
    | .binop op, b :: a :: s => binopVC op a b fun v => go next (v :: s) w
    | .br t, s => go t s w
    | .brfalse t, v :: s => match zeroTerm v with
      | some z => branch z w fun b w => go (if b then t else next) s w
      | none => .fail
    | .brtrue t, v :: s => match zeroTerm v with
      | some z => branch z w fun b w => go (if b then next else t) s w
      | none => .fail
    | .bcmp c t, b :: a :: s => match compareTerm c a b with
      | some r => branch r w fun b w => go (if b then t else next) s w
      | none => .fail
    | .ret, s => match f.method.returns, s with
      | none, [] => ret none w
      | some k, [v] => match acceptTerm k v with
        | some ok => need ok (ret (some v) w)
        | none => .fail
      | _, _ => .fail
    | _, _ => .fail
  | .starg n => match f.method.params[n]?, f.stack with
    | some k, v :: s => match acceptTerm k v with
      | some ok => need ok (goOn { f with pc := next, stack := s, args := f.args.set n v } w)
      | none => .fail
    | _, _ => .fail
  | .ldloc n => match f.locals[n]? with
    | some v => go next (v :: f.stack) w
    | none => .fail
  | .stloc n => match f.method.locals[n]?, f.stack with
    | some k, v :: s => match acceptTerm k v with
      | some ok => need ok (goOn { f with pc := next, stack := s, locals := f.locals.set n v } w)
      | none => .fail
    | _, _ => .fail
  | .ldnull => go next (.null :: f.stack) w
  | .neg => match f.stack with
    | .i32 a :: s => go next (.i32 (Term.mkSub (.lit 0) a).mkWrap32 :: s) w
    | .i64 a :: s => go next (.i64 (Term.mkSub (.lit 0) a).mkWrap64 :: s) w
    | _ => .fail
  | .convI4 => match f.stack with
    | .i32 a :: s => go next (.i32 a :: s) w
    | .i64 a :: s => go next (.i32 a.mkWrap32 :: s) w
    | .size t :: s => go next (.i32 t :: s) w
    | _ => .fail
  | .ldlen => match f.stack with
    | .loc l :: s => match locItems p.image params l with
      | some (false, _) => nonNull (.loc l) w fun w => .assume (lengthTerm l) (go next (.size (.len l) :: s) w)
      | _ => .fail
    | _ => .fail
  | .ldelemI4 => elementVC params p false .int32 f.stack w fun v s w => go next (v :: s) w
  | .ldelemI8 => elementVC params p false .int64 f.stack w fun v s w => go next (v :: s) w
  | .ldelemRef => elementVC params p false (.ref none) f.stack w fun v s w => go next (v :: s) w
  | .isinst t => match p.image.cls t, f.stack with
    | some _, v :: s => isinstVC p.image params v t w fun v w => go next (v :: s) w
    | _, _ => .fail
  | .leave t =>
    let to := f.code.leave f.pc t
    goOn { f with code := to.1, pc := to.2, stack := [] } w
  | .endfinally => match f.code.pending with
    | some (.goto t) =>
      let to := f.code.leave f.pc t
      goOn { f with code := to.1, pc := to.2, stack := [] } w
    | _ => .fail
  | .rethrow => .fail
  | .address _ => .fail
  | .noValue | .target | .nothing => go next (.null :: f.stack) w
  | .dropTarget => match f.stack with
    | _ :: s => go next s w
    | [] => .fail
  | .asThis _ => go next f.stack w
  | .castclass t => match p.image.cls t, f.stack with
    | some _, v :: s => castVC p.image params v t w fun v w => go next (v :: s) w
    | _, _ => .fail
  | .convOvfI4 => match f.stack with
    | .i32 a :: s => go next (.i32 a :: s) w
    | .i64 a :: s => need a.fits32 (go next (.i32 a :: s) w)
    | _ => .fail
  | .not => match f.stack with
    | .i32 a :: s => go next (.i32 (Term.mkSub (.lit (-1)) a) :: s) w
    | .i64 a :: s => go next (.i64 (Term.mkSub (.lit (-1)) a) :: s) w
    | _ => .fail
  | .num op => match f.stack with
    | b :: a :: s => match a.num, b.num with
      | some (wa, a), some (wb, b) =>
        if wa = wb then need (numTerm op wa a b).1 (go next ((numTerm op wa a b).2.low wa :: s) w) else .fail
      | _, _ => .fail
    | _ => .fail
  | .shift op => match f.stack with
    | .i32 n :: a :: s => match a.num with
      | some (wide, a) => amountVC n 0 (if wide then 64 else 32) w fun n w => go next ((shiftTerm op wide a n).low wide :: s) w
      | none => .fail
    | _ => .fail
  | .conv t => match f.stack with
    | a :: s => match a.num with
      | some (wide, a) => go next ((convertTerm t wide a).low t.wide :: s) w
      | none => .fail
    | _ => .fail
  | .convOvf t un => match f.stack with
    | a :: s => match a.num with
      | some (wide, a) =>
        let n := if un then a.unsigned wide else a
        need (n.between t.range) (go next (n.low t.wide :: s) w)
      | none => .fail
    | _ => .fail
  | .flagUn c => match f.stack with
    | b :: a :: s => match compareUnTerm c a b with
      | some r => go next (.i32 r.mkFlag :: s) w
      | none => .fail
    | _ => .fail
  | .bcmpUn c t => match f.stack with
    | b :: a :: s => match compareUnTerm c a b with
      | some r => branch r w fun b w => go (if b then t else next) s w
      | none => .fail
    | _ => .fail
  | .switch ts => match f.stack with
    | .i32 v :: s => switchVC v.mkUns32 0 ts next w fun pc w => go pc s w
    | _ => .fail
  | .ldfld t => match f.stack with
    | v :: s => loadVC p.image params v t false w fun r w => match r with
      | some v => go next (v :: s) w
      | none => .fail
    | _ => .fail
  | .stfld t => match f.stack with
    | v :: o :: s => storeVC p.image params o t v w fun w => go next s w
    | _ => .fail
  | .ldsfld t => match assoc p.image.statics t with
    | some s => match assoc w.statics t, s with
      | some v, _ => go next (v :: f.stack) w
      | none, .cache _ _ => go next (.loc (.static t) :: f.stack) w
      | none, .instance _ => .assume (.not (isNull (.static t)))
          (go next (.loc (.static t) :: f.stack) { w with path := (isNull (.static t), false) :: w.path })
    | none => .fail
  | .stsfld t => match assoc p.image.statics t, f.stack with
    | some _, v :: s => go next s { w with statics := (t, v) :: w.statics }
    | _, _ => .fail
  | .ldftn t => match p.image.method t with
    | some _ => go next (.code t :: f.stack) w
    | none => .fail
  | .newobj t => match p.image.method t with
    | some m => match p.image.cls m.owner, spop (m.params.length - 1) f.stack with
      | some c, some (args, rest) =>
        let object := SVal.new w.news.length
        enterVC p t (object :: args) fun callee =>
          call callee { w with news := w.news ++ [.inst c []] } { f with pc := next, stack := rest } (some object)
      | _, _ => .fail
    | none => match assoc p.image.externals t, f.stack with
      | some .delegateNew, .code m :: target :: s =>
        let make := fun (bound : Option Nat) w => if p.image.canBind bound m then
            go next (.new w.news.length :: s) { w with news := w.news ++ [.delegate target m] }
          else .fail
        match target with
        | .null => make none w
        | target => nonNull target w (make (some 0))
      | _, _ => .fail
  | .call t => match p.image.method t with
    | some m => if isCounter w t then countVC params p m f.stack w fun s w => go next s w else match spop m.params.length f.stack with
      | some (args, rest) => enterVC p t args fun callee => call callee w { f with pc := next, stack := rest } none
      | none => .fail
    | none => match assoc p.image.externals t, f.stack with
      | some .objectInit, .loc _ :: s | some .objectInit, .new _ :: s | some .objectInit, .null :: s => go next s w
      | some .comparerNew, hash :: d :: s =>
        if (sameTerm hash hash).isSome then nonNull d w fun w => match delegateOf p w d with
          | some (m, target) => go next (.new w.news.length :: s) { w with news := w.news ++ [.comparer (target.getD .null) m] }
          | none => .fail
        else .fail
      | some .sequenceEqual, stack => sequenceVC params p stack w each fun s w => go next s w
      | _, _ => .fail
  | .callvirt t => match p.image.method t with
    | some m => match spop m.params.length f.stack with
      | some (this :: args, rest) => nonNull this w fun w => match dispatchTo params p m w this with
        | some target => enterVC p target (this :: args) fun callee => call callee w { f with pc := next, stack := rest } none
        | none => .fail
      | _ => .fail
    | none => match assoc p.image.externals t with
      | some (.delegateInvoke ps returns) => match spop (ps.length + 1) f.stack with
        | some (this :: args, rest) => nonNull this w fun w => match delegateOf p w this with
          | some (m, target) =>
            if (p.image.method m).any (·.returns == returns) then
              match target with
              | some (.loc l) => .assume (.not (isNull l)) (enterVC p m (.loc l :: args) fun callee => call callee w { f with pc := next, stack := rest } none)
              | some o => enterVC p m (o :: args) fun callee => call callee w { f with pc := next, stack := rest } none
              | none => enterVC p m args fun callee => call callee w { f with pc := next, stack := rest } none
            else .fail
          | none => .fail
        | _ => .fail
      | some .listCount => match f.stack with
        | .loc l :: s => match locItems p.image params l with
          | some (true, _) => nonNull (.loc l) w fun w => .assume (lengthTerm l) (go next (.i32 (.len l) :: s) w)
          | _ => .fail
        | _ => .fail
      | some (.listItem k) => elementVC params p true k f.stack w fun v s w => go next (v :: s) w
      | _ => .fail
  | _ => .fail

def SFrame.push (f : SFrame) : Option SVal → SFrame
  | some v => { f with stack := v :: f.stack }
  | none => f

def runVC : Nat → SFrame → SWorld → (Option SVal → SWorld → VC) → VC
  | 0, _, _, _ => .fail
  | fuel + 1, f, w, k => match fetch f.code.instrs f.pc with
    | none => .fail
    | some (instr, next) => execVC params p f w next instr
        (fun f w => runVC fuel f w k)
        (fun callee w resume made => runVC fuel callee w fun v w => runVC fuel (resume.push (made.or v)) w k)
        k (runVC fuel)
end

/-! ## The contract -/

/-- The arguments from position `n` on, and what their types say about them. -/
def start : List Kind → Nat → Option (List SVal × Term)
  | [], _ => some ([], .tt)
  | k :: ks, n => match start ks (n + 1) with
    | none => none
    | some (vs, known) => match k with
      | .bool => some (.i32 (.flag (.eq (.arg n) (.lit 1))) :: vs, (Term.and (.le (.lit 0) (.arg n)) (.le (.arg n) (.lit 1))).mkAnd known)
      | .int32 => some (.i32 (.arg n) :: vs, (Term.fits32 (.arg n)).mkAnd known)
      | .int64 => some (.i64 (.arg n) :: vs, (Term.fits64 (.arg n)).mkAnd known)
      | .num t => some ((if t.wide then .i64 (.arg n) else .i32 (.arg n)) :: vs, (Term.between (.arg n) t.slot).mkAnd known)
      | .ref _ | .items _ _ => some (.loc (.arg n) :: vs, (Term.le (.lit (-1)) (.addr (.arg n))).mkAnd known)
      | .other => none

def scalarResult : Option Kind → Option SVal → Option (Option (Ty × Term))
  | some .bool, some v => (valueTerm .bool v).map fun t => some (.bool, t)
  | some .int32, some v => (valueTerm .int32 v).map fun t => some (.int32, t)
  | some .int64, some v => (valueTerm .int64 v).map fun t => some (.int64, t)
  | some (.num n), some v => (valueTerm n.ty v).map fun t => some (n.ty, t)
  | _, _ => some none

/-- `this` is not null. -/
def thisTerm (isStatic : Bool) : List SVal → Term
  | .loc l :: _ => if isStatic then .tt else .not (isNull l)
  | _ => .tt

/-- Everything that is left to show for the rule. -/
def conditions (c : Contract) (p : Program) (fuel : Nat) : VC :=
  match start c.params 0, p.image.method p.image.entry with
  | some (args, known), some m => if c.items.isEmpty = false then .fail else
    .assume known (.assume (thisTerm m.isStatic args) (
      observeAll c.params p args none c.observe ⟨[], [], [], learn [] (thisTerm m.isStatic args) true, [], none⟩ fun env w =>
        match translate env none c.requires with
        | some (.bool, d, v) => .assume (d.mkAnd v) (
          enterVC p p.image.entry args fun f =>
            runVC c.params p fuel f { w with path := learn w.path (d.mkAnd v) true } fun r w =>
              observeAll c.params p args r c.observe w fun env _ => match scalarResult c.returns r with
                | some result => match translate env result c.ensures with
                  | some (.bool, d, v) => .done (d.mkAnd v)
                  | _ => .fail
                | none => .fail)
        | _ => .fail))
  | _, _ => .fail

end Selvage.Program
