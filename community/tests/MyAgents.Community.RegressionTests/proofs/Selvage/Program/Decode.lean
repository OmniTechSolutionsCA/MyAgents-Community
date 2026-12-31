import Selvage.Program.Model

/-!
# Decoder of programs (ADR-05)

`load` decodes the body of every method of an image. An opcode of ADR-04 is decoded by the decoder of
ADR-04; here are only the additional ones. A fat header may name local variables; then it must ask for
their initialisation, and its signature token must be the one the table describes.
-/

namespace Selvage.Program
open Selvage.Cil (uLE int8 int32LE jump)

def shortUn (c : UCond) (off d : Nat) (rest : List Nat) : Option (Instr × Nat × List Nat) :=
  (jump (off + 2) (int8 d)).map fun t => (.bcmpUn c t, off + 2, rest)

def longUn (c : UCond) (off b0 b1 b2 b3 : Nat) (rest : List Nat) : Option (Instr × Nat × List Nat) :=
  (jump (off + 5) (int32LE [b0, b1, b2, b3])).map fun t => (.bcmpUn c t, off + 5, rest)

/-- An instruction whose operand is a metadata token. -/
def withToken (k : Nat → Instr) (next b0 b1 b2 b3 : Nat) (rest : List Nat) : Option (Instr × Nat × List Nat) :=
  some (k (uLE [b0, b1, b2, b3]), next, rest)

/-- The targets of a `switch`, relative to the instruction after it. -/
def switchTargets : Nat → Nat → List Nat → Option (List Nat × List Nat)
  | 0, _, rest => some ([], rest)
  | n + 1, next, b0 :: b1 :: b2 :: b3 :: rest => do
    let t ← jump next (int32LE [b0, b1, b2, b3])
    let (ts, rest) ← switchTargets n next rest
    pure (t :: ts, rest)
  | _ + 1, _, _ => none

def decodeOne (off : Nat) : List Nat → Option (Instr × Nat × List Nat)
  | 0x06 :: r => some (.ldloc 0, off + 1, r)
  | 0x07 :: r => some (.ldloc 1, off + 1, r)
  | 0x08 :: r => some (.ldloc 2, off + 1, r)
  | 0x09 :: r => some (.ldloc 3, off + 1, r)
  | 0x0A :: r => some (.stloc 0, off + 1, r)
  | 0x0B :: r => some (.stloc 1, off + 1, r)
  | 0x0C :: r => some (.stloc 2, off + 1, r)
  | 0x0D :: r => some (.stloc 3, off + 1, r)
  | 0x0F :: i :: r => some (.address (.arg i), off + 2, r)
  | 0x10 :: i :: r => some (.starg i, off + 2, r)
  | 0x11 :: i :: r => some (.ldloc i, off + 2, r)
  | 0x12 :: i :: r => some (.address (.loc i), off + 2, r)
  | 0x13 :: i :: r => some (.stloc i, off + 2, r)
  | 0x14 :: r => some (.ldnull, off + 1, r)
  | 0x28 :: b0 :: b1 :: b2 :: b3 :: r => withToken .call (off + 5) b0 b1 b2 b3 r
  | 0x34 :: d :: r => shortUn .ge off d r
  | 0x35 :: d :: r => shortUn .gt off d r
  | 0x36 :: d :: r => shortUn .le off d r
  | 0x37 :: d :: r => shortUn .lt off d r
  | 0x41 :: b0 :: b1 :: b2 :: b3 :: r => longUn .ge off b0 b1 b2 b3 r
  | 0x42 :: b0 :: b1 :: b2 :: b3 :: r => longUn .gt off b0 b1 b2 b3 r
  | 0x43 :: b0 :: b1 :: b2 :: b3 :: r => longUn .le off b0 b1 b2 b3 r
  | 0x44 :: b0 :: b1 :: b2 :: b3 :: r => longUn .lt off b0 b1 b2 b3 r
  | 0x45 :: b0 :: b1 :: b2 :: b3 :: r =>
    let n := uLE [b0, b1, b2, b3]
    if 4 * n ≤ r.length then
      let next := off + 5 + 4 * n
      (switchTargets n next r).map fun (ts, rest) => (.switch ts, next, rest)
    else none
  | 0x5B :: r => some (.num .div, off + 1, r)
  | 0x5C :: r => some (.num .divUn, off + 1, r)
  | 0x5D :: r => some (.num .rem, off + 1, r)
  | 0x5E :: r => some (.num .remUn, off + 1, r)
  | 0x62 :: r => some (.shift .shl, off + 1, r)
  | 0x63 :: r => some (.shift .shr, off + 1, r)
  | 0x64 :: r => some (.shift .shrUn, off + 1, r)
  | 0x65 :: r => some (.neg, off + 1, r)
  | 0x66 :: r => some (.not, off + 1, r)
  | 0x67 :: r => some (.conv .i8, off + 1, r)
  | 0x68 :: r => some (.conv .i16, off + 1, r)
  | 0x69 :: r => some (.convI4, off + 1, r)
  | 0x6D :: r => some (.conv .u32, off + 1, r)
  | 0x6E :: r => some (.conv .u64, off + 1, r)
  | 0x6F :: b0 :: b1 :: b2 :: b3 :: r => withToken .callvirt (off + 5) b0 b1 b2 b3 r
  | 0x72 :: b0 :: b1 :: b2 :: b3 :: r => withToken .ldstr (off + 5) b0 b1 b2 b3 r
  | 0x73 :: b0 :: b1 :: b2 :: b3 :: r => withToken .newobj (off + 5) b0 b1 b2 b3 r
  | 0x74 :: b0 :: b1 :: b2 :: b3 :: r => withToken .castclass (off + 5) b0 b1 b2 b3 r
  | 0x75 :: b0 :: b1 :: b2 :: b3 :: r => withToken .isinst (off + 5) b0 b1 b2 b3 r
  | 0x7A :: r => some (.throw, off + 1, r)
  | 0x7B :: b0 :: b1 :: b2 :: b3 :: r => withToken .ldfld (off + 5) b0 b1 b2 b3 r
  | 0x7C :: b0 :: b1 :: b2 :: b3 :: r => withToken (.address ∘ .field) (off + 5) b0 b1 b2 b3 r
  | 0x7D :: b0 :: b1 :: b2 :: b3 :: r => withToken .stfld (off + 5) b0 b1 b2 b3 r
  | 0x7E :: b0 :: b1 :: b2 :: b3 :: r => withToken .ldsfld (off + 5) b0 b1 b2 b3 r
  | 0x80 :: b0 :: b1 :: b2 :: b3 :: r => withToken .stsfld (off + 5) b0 b1 b2 b3 r
  | 0x82 :: r => some (.convOvf .i8 true, off + 1, r)
  | 0x83 :: r => some (.convOvf .i16 true, off + 1, r)
  | 0x84 :: r => some (.convOvf .i32 true, off + 1, r)
  | 0x85 :: r => some (.convOvf .i64 true, off + 1, r)
  | 0x86 :: r => some (.convOvf .u8 true, off + 1, r)
  | 0x87 :: r => some (.convOvf .u16 true, off + 1, r)
  | 0x88 :: r => some (.convOvf .u32 true, off + 1, r)
  | 0x89 :: r => some (.convOvf .u64 true, off + 1, r)
  | 0x8E :: r => some (.ldlen, off + 1, r)
  | 0x94 :: r => some (.ldelemI4, off + 1, r)
  | 0x96 :: r => some (.ldelemI8, off + 1, r)
  | 0x9A :: r => some (.ldelemRef, off + 1, r)
  | 0xB3 :: r => some (.convOvf .i8 false, off + 1, r)
  | 0xB4 :: r => some (.convOvf .u8 false, off + 1, r)
  | 0xB5 :: r => some (.convOvf .i16 false, off + 1, r)
  | 0xB6 :: r => some (.convOvf .u16 false, off + 1, r)
  | 0xB7 :: r => some (.convOvfI4, off + 1, r)
  | 0xB8 :: r => some (.convOvf .u32 false, off + 1, r)
  | 0xB9 :: r => some (.convOvf .i64 false, off + 1, r)
  | 0xBA :: r => some (.convOvf .u64 false, off + 1, r)
  | 0xD1 :: r => some (.conv .u16, off + 1, r)
  | 0xD2 :: r => some (.conv .u8, off + 1, r)
  | 0xD7 :: r => some (.num .addOvfUn, off + 1, r)
  | 0xD9 :: r => some (.num .mulOvfUn, off + 1, r)
  | 0xDB :: r => some (.num .subOvfUn, off + 1, r)
  | 0xDC :: r => some (.endfinally, off + 1, r)
  | 0xDD :: b0 :: b1 :: b2 :: b3 :: r => (Cil.jump (off + 5) (Cil.int32LE [b0, b1, b2, b3])).map fun t => (.leave t, off + 5, r)
  | 0xDE :: b0 :: r => (Cil.jump (off + 2) (Cil.int8 b0)).map fun t => (.leave t, off + 2, r)
  | 0xFE :: 0x03 :: r => some (.flagUn .gt, off + 2, r)
  | 0xFE :: 0x05 :: r => some (.flagUn .lt, off + 2, r)
  | 0xFE :: 0x06 :: b0 :: b1 :: b2 :: b3 :: r => withToken .ldftn (off + 6) b0 b1 b2 b3 r
  | 0xFE :: 0x1A :: r => some (.rethrow, off + 2, r)
  | 0xFE :: 0x15 :: b0 :: b1 :: b2 :: b3 :: r => withToken (.address ∘ .init) (off + 6) b0 b1 b2 b3 r
  | bytes => (Cil.decodeOne off bytes).map fun (i, next, rest) => (.core i, next, rest)

def decodeCode : Nat → Nat → List Nat → Option (List (Nat × Instr × Nat))
  | _, _, [] => some []
  | 0, _, _ :: _ => none
  | fuel + 1, off, bytes@(_ :: _) => do
    let (i, next, rest) ← decodeOne off bytes
    let tail ← decodeCode fuel next rest
    pure ((off, i, next) :: tail)

/-- One clause of the table of protected regions (ECMA-335 II.25.4.6): a `catch` or a `finally`; a filter and a fault handler are outside the profile. -/
def region (flags start size handler length type : Nat) : Option Region :=
  if flags = 0 then some ⟨start, start + size, handler, handler + length, some type⟩
  else if flags = 2 then some ⟨start, start + size, handler, handler + length, none⟩ else none

def smallClauses : List Nat → Option (List Region)
  | [] => some []
  | f0 :: f1 :: s0 :: s1 :: n :: h0 :: h1 :: l :: t0 :: t1 :: t2 :: t3 :: rest => do
    let r ← region (uLE [f0, f1]) (uLE [s0, s1]) n (uLE [h0, h1]) l (uLE [t0, t1, t2, t3])
    pure (r :: (← smallClauses rest))
  | _ => none

def fatClauses : List Nat → Option (List Region)
  | [] => some []
  | f0 :: f1 :: f2 :: f3 :: s0 :: s1 :: s2 :: s3 :: n0 :: n1 :: n2 :: n3 :: h0 :: h1 :: h2 :: h3 :: l0 :: l1 :: l2 :: l3 :: t0 :: t1 :: t2 :: t3 :: rest => do
    let r ← region (uLE [f0, f1, f2, f3]) (uLE [s0, s1, s2, s3]) (uLE [n0, n1, n2, n3]) (uLE [h0, h1, h2, h3]) (uLE [l0, l1, l2, l3]) (uLE [t0, t1, t2, t3])
    pure (r :: (← fatClauses rest))
  | _ => none

/-- The one section behind the code (ECMA-335 II.25.4.5), which starts at the next multiple of four bytes. -/
def sections (size : Nat) (bytes : List Nat) : Option (List Region) :=
  let pad := (4 - size % 4) % 4
  match bytes.drop pad with
  | 0x01 :: n :: _ :: _ :: clauses => if clauses.length + 4 = n then smallClauses clauses else none
  | 0x41 :: n0 :: n1 :: n2 :: clauses => if clauses.length + 4 = uLE [n0, n1, n2] then fatClauses clauses else none
  | _ => none

/-- A method body with its header (ECMA-335 II.25.4). `localsToken` and `locals` come from the table. -/
def decode (localsToken : Nat) (locals : List Kind) (body : List Nat) : Option Code :=
  if body.all (· < 256) then
    match body with
    | h :: code =>
      if h % 4 = 2 then
        if code.length = h / 4 ∧ localsToken = 0 ∧ locals = [] then (decodeCode code.length 0 code).map fun c => ⟨8, c, [], none⟩ else none
      else if h % 4 = 3 then
        match code with
        | f1 :: s0 :: s1 :: c0 :: c1 :: c2 :: c3 :: t0 :: t1 :: t2 :: t3 :: il =>
          let flags := h + 256 * (f1 % 16)
          if f1 / 16 = 3 ∧ flags % 8 = 3 ∧ uLE [t0, t1, t2, t3] = localsToken
              ∧ (localsToken = 0 → locals = []) ∧ (locals = [] ∨ (flags / 16) % 2 = 1) then
            let size := uLE [c0, c1, c2, c3]
            if (flags / 8) % 2 = 0 then
              if il.length = size then (decodeCode size 0 il).map fun c => ⟨uLE [s0, s1], c, [], none⟩ else none
            else do
              let c ← decodeCode size 0 (il.take size)
              pure ⟨uLE [s0, s1], c, ← sections size (il.drop size), none⟩
          else none
        | _ => none
      else none
    | [] => none
  else none

/-! ## Addresses (ADR-20, ADR-23)

The model has no addresses. A `Nullable<T>` that has a value is a reference to an object that nothing changes, one without is null. IL calls
its methods on the address of the variable; where the call directly follows, that is the same as passing the value.

A struct of the assembly is a reference as well, to an object that only its constructor writes to. The address of a variable that holds one is the
value in it as long as nothing is stored: `Program.valid` refuses a store to the variable while its address is on the stack, and a write through it. -/

/-- The offsets to which an instruction jumps. -/
def Instr.targets : Instr → List Nat
  | .core (.br t) | .core (.brfalse t) | .core (.brtrue t) | .core (.bcmp _ t) | .bcmpUn _ t | .leave t => [t]
  | .switch ts => ts
  | _ => []

/-- What can stand between the address of a new value and the call of its constructor: no jump, no end and no other new value. -/
def Instr.goesOn : Instr → Bool
  | .core .ret | .throw | .endfinally | .rethrow | .address (.loc _) | .address (.init _) => false
  | i => i.targets == []

/-- The value the variable has where the address was asked for. -/
def Address.value : Address → Option Instr
  | .arg n => some (.core (.ldarg n))
  | .loc n => some (.ldloc n)
  | .field t => some (.ldfld t)
  | .init _ => none

/-- A number for each variable of a method: even for the local ones, odd for the parameters. -/
def Address.slot : Address → Nat
  | .arg n => 2 * n + 1
  | .loc n => 2 * n
  | .field _ | .init _ => 0

/-- The token of the constructor that stands for `initobj`: the same row in a table that metadata does not have. Its body does nothing. -/
def zeroOf (type : Nat) : Nat := type + 0x78000000

/-- `new T?(v)` in place, behind the address of a variable: makes the value and stores it with `store`. Null has stood on the stack for the
    address. The five bytes of the call are three instructions then. -/
def storeNew (constructors jumped : List Nat) (store : Instr) : List (Nat × Instr × Nat) → Option (List (Nat × Instr × Nat))
  | [] => none
  | (o, i, next) :: rest => if jumped.contains o then none else match i with
    | .call t => if constructors.contains t then some ((o, .newobj t, o + 1) :: (o + 1, store, o + 2) :: (o + 2, .dropTarget, next) :: rest)
      else (storeNew constructors jumped store rest).map ((o, i, next) :: ·)
    | i => if i.goesOn then (storeNew constructors jumped store rest).map ((o, i, next) :: ·) else none

/-- `structs` says which parameters hold a struct; only those are set in place, so that the address of another one is still read. -/
def markNew (constructors jumped : List Nat) (structs : Nat → Bool) : List (Nat × Instr × Nat) → List (Nat × Instr × Nat)
  | [] => []
  | (o, i, next) :: rest =>
    let rest := markNew constructors jumped structs rest
    let store : Option Instr := match i with
      | .address (.loc n) => some (.stloc n)
      | .address (.arg n) => if structs n then some (.starg n) else none
      | _ => none
    match store.bind (storeNew constructors jumped · rest) with
    | some stored => (o, .target, next) :: stored
    | none => (o, i, next) :: rest

/-- Whether a described method reads the value whose address was just asked for: at once, or after a constant as its argument. -/
def readsNext (readers jumped : List Nat) : List (Nat × Instr × Nat) → Bool
  | [] => false
  | (o, i, _) :: rest => !jumped.contains o && match i with
    | .call t => readers.contains t
    | .core (.ldcI4 _) | .core (.ldcI8 _) | .core .convI8 => readsNext readers jumped rest
    | _ => false

/-- `x = null` in place: `initobj` directly behind the address. For a field its object stays on the stack, and the six bytes of `initobj` are two
    instructions then. For a struct it makes a new one with zeros. -/
def markEmpty (structs jumped : List Nat) : List (Nat × Instr × Nat) → List (Nat × Instr × Nat)
  | (o, .address a, n) :: (o', .address (.init t), n') :: rest =>
    if jumped.contains o' then (o, .address a, n) :: (o', .address (.init t), n') :: markEmpty structs jumped rest else
    let value := if structs.contains t then .newobj (zeroOf t) else .noValue
    match a with
    | .arg i => (o, value, n) :: (o', .starg i, n') :: markEmpty structs jumped rest
    | .loc i => (o, value, n) :: (o', .stloc i, n') :: markEmpty structs jumped rest
    | .field f => (o, .core .nop, n) :: (o', value, o' + 1) :: (o' + 1, .stfld f, n') :: markEmpty structs jumped rest
    | a => (o, .address a, n) :: (o', .address (.init t), n') :: markEmpty structs jumped rest
  | e :: rest => e :: markEmpty structs jumped rest
  | [] => []

/-- Whether the kind is a struct of the assembly. -/
def Kind.isStruct (structs : List Nat) : Kind → Bool
  | .ref (some c) => structs.contains c
  | _ => false

/-- The value of a parameter or a local variable that holds a struct, in place of its address. The two bytes of the instruction are two
    instructions then. With `next` only where a field or a method of it is read at once; the others can be the place of a new value. -/
def markThis (i : Image) (m : Method) (readers : List Nat) (next : Bool) : List (Nat × Instr × Nat) → List (Nat × Instr × Nat)
  | [] => []
  | (o, a, n) :: rest =>
    let read := !next || match rest with
      | (_, .ldfld _, _) :: _ => true
      | (_, .call t, _) :: _ => readers.contains t
      | _ => false
    let kind := match a with
      | .address (.arg k) => m.params[k]?
      | .address (.loc k) => m.locals[k]?
      | _ => none
    match a with
    | .address place => match place.value with
      | some v => if read && kind.any (·.isStruct i.structs) then (o, v, o + 1) :: (o + 1, .asThis place.slot, n) :: markThis i m readers next rest
        else (o, a, n) :: markThis i m readers next rest
      | none => (o, a, n) :: markThis i m readers next rest
    | _ => (o, a, n) :: markThis i m readers next rest

/-- Resolves the addresses whose use directly follows. What is left is no valid code: an address nobody resolves, and a described method
    that is called on anything but an address. -/
def markReads (readers constructors jumped : List Nat) : Bool → List (Nat × Instr × Nat) → List (Nat × Instr × Nat)
  | _, [] => []
  | asked, (o, i, next) :: rest =>
    let (i, after) := match i, asked with
      | .address a, _ => match a.value with
        | some v => if readsNext readers jumped rest then (v, true) else (i, false)
        | none => (i, false)
      | .call _, true => (i, false)
      | .call t, _ => (if readers.contains t || constructors.contains t then .address (.init 0) else i, false)
      | .core (.ldcI4 _), true | .core (.ldcI8 _), true | .core .convI8, true => (i, true)
      | _, _ => (i, false)
    (o, i, next) :: markReads readers constructors jumped after rest

/-- The instance methods of the given types, first the constructors, then the others. -/
def Image.methodsOf (i : Image) (types : List Nat) : List Nat × List Nat :=
  let (constructors, readers) := (i.methods.filter fun m => !m.isStatic && types.contains m.owner).partition (·.returns.isNone)
  (constructors.map (·.token), readers.map (·.token))

def markAddresses (i : Image) (m : Method) (code : List (Nat × Instr × Nat)) : List (Nat × Instr × Nat) :=
  if i.optionals.isEmpty && i.structs.isEmpty then code else
  let (constructors, readers) := i.methodsOf i.optionals
  let (structConstructors, structReaders) := i.methodsOf i.structs
  let jumped := code.flatMap (·.2.1.targets)
  let stored := markNew (constructors ++ structConstructors) jumped (fun n => m.params[n]?.any (·.isStruct i.structs)) (markThis i m structReaders true (markEmpty i.structs jumped code))
  markReads readers constructors jumped false (markThis i m structReaders false stored)

/-! ## Strings (ADR-21)

A string is a reference to an object that nothing changes and that holds a number; two strings are equal if their numbers are. Whether two equal
strings are the same object is not what the model says, so valid code must not ask for it. -/

/-- The table of the tokens of `ldstr`; no method of the assembly has such a token. -/
def isText (token : Nat) : Bool := token / 0x1000000 == 0x70

/-- A string becomes the call of the method that makes it, and `null` directly before a comparison is marked: a string may be compared with nothing else. -/
def markTexts (i : Image) (code : List (Nat × Instr × Nat)) : List (Nat × Instr × Nat) :=
  if i.text.isNone then code else go code
where
  go : List (Nat × Instr × Nat) → List (Nat × Instr × Nat)
    | [] => []
    | (o, .ldstr t, n) :: rest => (o, if isText t && (i.method t).isSome then .call t else .ldstr t, n) :: go rest
    | (o, .ldnull, n) :: rest => (o, match rest with
        | (_, .core (.binop .ceq), _) :: _ | (_, .flagUn .gt, _) :: _ => .nothing
        | _ => .ldnull, n) :: go rest
    | e :: rest => e :: go rest

/-- A `static readonly` field with a constant (ADR-22): the image has a method with the token of the field that returns what the initializer stores, and a load
is the call of that method. No method of the assembly has the token of a field. -/
def markConstants (i : Image) (code : List (Nat × Instr × Nat)) : List (Nat × Instr × Nat) :=
  code.map fun
    | (o, .ldsfld t, n) => (o, if (i.method t).isSome then .call t else .ldsfld t, n)
    | e => e

/-! ## Protected regions (ADR-26)

`run` follows an exception to its handler and `leave` through every `finally`. That is what the runtime does if the regions are as ECMA-335 III.1.7.5 and
I.12.4.2 ask for; `tidy` checks what the model relies on. -/

/-- Whether the instruction never goes on with the next one. -/
def endsBlock : Instr → Bool
  | .core (.br _) | .throw | .leave _ | .endfinally | .rethrow => true
  | _ => false

/-- A piece of the code is entered only at `entry`, and left only by an exception, by `leave` if that is allowed, or by its last instruction. -/
def closed (code : List (Nat × Instr × Nat)) (start stop : Nat) (entry : Option Nat) (leaves : Bool) : Bool :=
  let within (pc : Nat) : Bool := decide (start ≤ pc ∧ pc < stop)
  code.any (·.1 == start) && code.any (·.2.2 == stop) && code.all fun (o, i, next) =>
    if within o then
      i != .core .ret && ((match i with | .leave _ => leaves | _ => false) || i.targets.all within) && (next != stop || endsBlock i)
    else i.targets.all (fun t => !within t || entry == some t) && (next != start || entry == some start || endsBlock i)

/-- Whether two pieces are apart, or one lies in the other. -/
def nested (a b : Nat × Nat) : Bool := decide (a.2 ≤ b.1 ∨ b.2 ≤ a.1 ∨ (a.1 ≤ b.1 ∧ b.2 ≤ a.2) ∨ (b.1 ≤ a.1 ∧ a.2 ≤ b.2))

def tidy (code : List (Nat × Instr × Nat)) : List Region → Bool
  | [] => true
  | r :: rest =>
    closed code r.start r.stop (some r.start) true && closed code r.handler r.last none r.catches.isSome &&
    decide (r.start < r.stop ∧ 0 < r.handler ∧ r.handler < r.last ∧ (r.stop ≤ r.handler ∨ r.last ≤ r.start)) &&
    rest.all (fun s =>
      nested (r.start, r.stop) (s.start, s.stop) && nested (r.start, r.stop) (s.handler, s.last) &&
      nested (r.handler, r.last) (s.start, s.stop) && nested (r.handler, r.last) (s.handler, s.last) &&
      -- An inner `try` comes first.
      ((r.start, r.stop) == (s.start, s.stop) || !decide (r.start ≤ s.start ∧ s.stop ≤ r.stop))) &&
    tidy code rest

/-- Whether `endfinally` stands only in a `finally` itself, not in a region inside of it, and `rethrow` only in a `catch` and in no other handler inside of it. -/
def placed (code : List (Nat × Instr × Nat)) (regions : List Region) : Bool := code.all fun (o, i, _) =>
  let within (a b : Nat) : Bool := decide (a ≤ o ∧ o < b)
  let covers (r : Region) (a b : Nat) : Bool := decide (a ≤ r.handler ∧ r.last ≤ b)
  match i with
  | .endfinally => regions.any fun r => r.catches.isNone && within r.handler r.last &&
      regions.all fun s => (!within s.start s.stop || covers r s.start s.stop) && (!within s.handler s.last || covers r s.handler s.last)
  | .rethrow => regions.any fun r => r.catches.isSome && within r.handler r.last && regions.all fun s => !within s.handler s.last || covers r s.handler s.last
  | _ => true

/-! ## `lock` (ADR-27)

A run is that of one thread. For it `Monitor.Enter` only checks for null, and `Monitor.Exit` does nothing if the run has entered before. The second holds in the code
that C# makes for `lock`, and only there the two calls get a meaning. -/

/-- Whether the region is what C# makes for `lock`: the local variable with the object, and the one that says whether it was entered. -/
def lockOf (externals : List (Nat × External)) (code : List (Nat × Instr × Nat)) (r : Region) : Option (Nat × Nat) :=
  let calls (t : Nat) (e : External) : Bool := assoc externals t == some e
  let part (a b : Nat) := code.filter fun e => decide (a ≤ e.1 ∧ e.1 < b)
  match r.catches, part r.start r.stop, (part r.handler r.last).filter (·.2.1 != .core .nop), (code.filter fun e => decide (e.2.2 ≤ r.start)).reverse with
  | none, (s, .ldloc o, a) :: (a', .address (.loc t), b) :: (b', .call enter, _) :: rest,
      [(_, .ldloc t', _), (_, .core (.brfalse f), _), (_, .ldloc o', _), (l, .call leave, _), (e, .endfinally, _)], (_, .stloc t'', n) :: (_, .core (.ldcI4 z), n') :: _ =>
    if calls enter .monitorEnter && calls leave .monitorExit && t == t' && t == t'' && o == o' && o != t && decide (l < f ∧ f ≤ e) && z == 0 && n == r.start && s == r.start && a == a' && b == b'
        && n' + 1 ≤ n && rest.all (fun e => ![.stloc o, .stloc t, .address (.loc o), .address (.loc t)].contains e.2.1)
        && code.all (fun e => !(e.2.1.targets.any fun q => decide (n' ≤ q ∧ q ≤ b)))
        then some (o, t) else none
  | _, _, _, _ => none

/-- `Enter` throws for null and then notes that it was entered; the seven bytes of the two instructions are four instructions then. `Exit` drops its argument. -/
def markLock (r : Region) (taken : Nat) : List (Nat × Instr × Nat) → List (Nat × Instr × Nat)
  | (o, .address (.loc t), n) :: (o', .call m, n') :: rest =>
    if t = taken ∧ r.guards o then (o, .core (.brtrue (o' + 1)), o') :: (o', .throwNew .argumentNull, o' + 1) :: (o' + 1, .core (.ldcI4 1), o' + 2) :: (o' + 2, .stloc t, n') :: markLock r taken rest
    else (o, .address (.loc t), n) :: markLock r taken ((o', .call m, n') :: rest)
  | (o, .call m, n) :: rest => (o, if r.handler ≤ o ∧ o < r.last then .core .pop else .call m, n) :: markLock r taken rest
  | e :: rest => e :: markLock r taken rest
  | [] => []

def markLocks (i : Image) (c : Code) : List (Nat × Instr × Nat) :=
  c.regions.foldl (init := c.instrs) fun done r => match lockOf i.externals c.instrs r with
    | some (_, taken) => markLock r taken done
    | none => done

/-- The code of every method that has a body. An abstract one has none; to run it is `stuck`. -/
def loadAll (i : Image) : List Method → Option (List (Nat × Code))
  | [] => some []
  | m :: rest => if m.body = [] then loadAll i rest else do
    let c ← decode m.localsToken m.locals m.body
    if tidy c.instrs c.regions && placed c.instrs c.regions then
      let cs ← loadAll i rest
      pure ((m.token, { c with instrs := markTexts i (markConstants i (markAddresses i m (markLocks i c))) }) :: cs)
    else none

/-- The exception of `throw new E(…)` if the code starts with it: `n` literals have been pushed. -/
def thrownBy (externals : List (Nat × External)) : Nat → List (Nat × Instr × Nat) → Option Exn
  | n, (_, .ldstr _, _) :: rest | n, (_, .ldnull, _) :: rest => thrownBy externals (n + 1) rest
  | n, (_, .call t, _) :: rest => if isText t then thrownBy externals (n + 1) rest else none
  | n, (_, .newobj t, _) :: (_, .throw, _) :: _ => match assoc externals t with
    | some (.exception e params) => if params = n then some e else none
    | _ => none
  | _, _ => none

/-- Puts `throwNew` where a `throw new E(…)` starts. Strings and the objects of .NET are otherwise outside the model; here
    nothing can happen between the first literal and the `throw`. -/
def markThrows (externals : List (Nat × External)) : List (Nat × Instr × Nat) → List (Nat × Instr × Nat)
  | [] => []
  | (o, i, n) :: rest => (match thrownBy externals 0 ((o, i, n) :: rest) with
      | some e => (o, .throwNew e, n)
      | none => (o, i, n)) :: markThrows externals rest

/-- The program of an image, if every body lies within the profile. -/
def load (image : Image) : Option Program := (loadAll image image.methods).bind fun codes =>
  some ⟨image, codes.map fun (t, c) => (t, { c with instrs := markThrows image.externals c.instrs })⟩

end Selvage.Program
