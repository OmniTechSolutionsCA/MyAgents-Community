import Selvage.Cil.Decode
import Selvage.Cil.Run
import Selvage.Cil.Check
import Selvage.Tactics

/-!
# Self-test of the CIL model

Proofs in the form the generator emits, on method bodies taken from Release builds of the
samples. The library build fails if one of them no longer holds.
-/

namespace Selvage.Cil.Examples
open Selvage Selvage.Cil

/-- `ApplyDiscount(long price, long discount) => checked(price - discount)`: tiny header, 4 bytes
    of IL (`ldarg.0; ldarg.1; sub.ovf; ret`). -/
def subBody : List Nat := [0x12, 0x02, 0x03, 0xDA, 0x2A]
def subMethod : Method := { maxStack := 8, code := [(0, .ldarg 0, 1), (1, .ldarg 1, 2), (2, .binop .subOvf, 3), (3, .ret, 4)] }
theorem subDecoded : decode subBody = some subMethod := by decide +kernel

def subContract : Selvage.Contract where
  params := [.int64, .int64]
  returns := .int64
  requires := .binary .and false (.binary .le false (.const (.int64 0)) (.param 1 .int64))
    (.binary .le false (.param 1 .int64) (.param 0 .int64))
  ensures := .binary .eq false (.result .int64) (.binary .sub true (.param 0 .int64) (.param 1 .int64))

theorem subHolds : Obligation subContract subBody := by
  refine ⟨subMethod, subDecoded, by decide +kernel, ?_⟩
  intro args typed pre
  have typed' : args.map Val.ty = [.int64, .int64] := typed
  obtain ⟨p0, p1, rfl⟩ : ∃ (p0 : BitVec 64) (p1 : BitVec 64), args = [.int64 p0, .int64 p1] := by
    match args, typed' with
    | [.int64 p0, .int64 p1], _ => exact ⟨p0, p1, rfl⟩
  clear typed typed'
  have r0 := toInt_range_64 p0
  have r1 := toInt_range_64 p1
  simp only [subContract] at pre
  sel_unfold at pre
  sel_facts at pre
  have f0 : -2 ^ 63 ≤ p0.toInt - p1.toInt ∧ p0.toInt - p1.toInt < 2 ^ 63 := by omega
  have v0 : (p0 - p1).toInt = p0.toInt - p1.toInt := by
    rw [BitVec.toInt_sub]; simp only [Int.bmod_def]; omega
  refine ⟨.int64 (p0 - p1), returns_of 5 (fun k => ?run), rfl, ?post⟩
  case run => sel_run [subMethod]
  case post =>
    simp only [subContract]
    sel_unfold
    first
    | (sel_arith; done)
    | (simp [] <;> omega)
    | omega

/-- `Outstanding(long total, long paid) => paid > total ? 0 : checked(total - paid)` with a
    conditional branch (`bgt.s`), tiny header. -/
def branchBody : List Nat := [0x2E, 0x02, 0x03, 0x30, 0x03, 0x16, 0x6A, 0x2A, 0x02, 0x03, 0xDA, 0x2A]
def branchMethod : Method := { maxStack := 8, code := [(0, .ldarg 0, 1), (1, .ldarg 1, 2), (2, .bcmp .gt 7, 4),
  (4, .ldcI4 0, 5), (5, .convI8, 6), (6, .ret, 7), (7, .ldarg 0, 8), (8, .ldarg 1, 9), (9, .binop .subOvf, 10), (10, .ret, 11)] }
theorem branchDecoded : decode branchBody = some branchMethod := by decide +kernel

/-- Both paths of the branch, each with the condition in the context. -/
example (k : Nat) (p0 p1 : BitVec 64) (c0 : p1.toInt < p0.toInt) (pre : 0 ≤ p1.toInt) :
    run branchMethod [.i64 p0, .i64 p1] (k + 11) 0 [] = .returned (.i64 (p0 - p1)) := by
  have r0 := toInt_range_64 p0
  have r1 := toInt_range_64 p1
  sel_run [branchMethod]
example (k : Nat) (p0 p1 : BitVec 64) (c0 : ¬ p1.toInt < p0.toInt) :
    run branchMethod [.i64 p0, .i64 p1] (k + 11) 0 [] = .returned (.i64 0) := by
  sel_run [branchMethod]

/-- A body outside the profile is rejected: `ldloc.0` (0x06) needs locals. -/
example : decode [0x0A, 0x06, 0x2A] = none := by decide +kernel
/-- A tiny header whose size does not match the bytes is rejected. -/
example : decode [0x16, 0x02, 0x2A] = none := by decide +kernel
/-- A fat header with further sections (exception handlers) is rejected. -/
example : decode [0x1B, 0x30, 0x02, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x2A] = none := by decide +kernel
/-- A fat header without sections and without locals is accepted. -/
example : decode [0x13, 0x30, 0x02, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x2A] =
    some { maxStack := 2, code := [(0, .ret, 1)] } := by decide +kernel

/-- Checked overflow throws: `long.MaxValue + 1` with `add.ovf`. -/
def ovfMethod : Method := { maxStack := 8, code := [(0, .ldarg 0, 1), (1, .ldcI4 1, 2), (2, .convI8, 3), (3, .binop .addOvf, 4), (4, .ret, 5)] }
example : run ovfMethod [.i64 (BitVec.ofInt 64 (2 ^ 63 - 1))] 10 0 [] = .threw := by decide +kernel
/-- Mixed widths get stuck: `int64 + int32` without `conv.i8`. -/
example : run { maxStack := 8, code := [(0, .ldarg 0, 1), (1, .ldcI4 1, 2), (2, .binop .add, 3), (3, .ret, 4)] }
    [.i64 5] 10 0 [] = .stuck := by decide +kernel
/-- `ret` needs exactly one value on the stack. -/
example : run { maxStack := 8, code := [(0, .ldarg 0, 1), (1, .ldarg 0, 2), (2, .ret, 3)] } [.i64 5] 10 0 [] = .stuck := by
  decide +kernel
/-- A jump into the middle of an instruction gets stuck. -/
example : run { maxStack := 8, code := [(0, .br 1, 2), (2, .ret, 3)] } [] 10 0 [] = .stuck := by decide +kernel

/-- A concrete case decided by execution: the rule `result ≥ 0` for `ApplyDiscount(7, 3)`. -/
def nonNegative : Selvage.Contract where
  params := [.int64, .int64]
  returns := .int64
  requires := .const (.bool true)
  ensures := .binary .ge false (.result .int64) (.const (.int64 0))
example : checkAt nonNegative subMethod 10 [.int64 7, .int64 3] = true := by decide +kernel
example : checkAt nonNegative subMethod 10 [.int64 3, .int64 7] = false := by decide +kernel

end Selvage.Cil.Examples
