import Selvage.Cil.Semantics

/-!
# Symbolic execution of a decoded method (ADR-04)

`sel_run` executes `run` instruction by instruction on symbolic arguments. Each step unfolds one
unit of fuel at a concrete offset (`run_succ`), evaluates the instruction and decides the marked
conditions (`test`) from the facts in the context with `omega`. A condition the facts do not
decide stays in the goal; the proof generator splits on branch conditions beforehand, so that
every path is decided. The fuel is `k + n` with `k` free, see `returns_of`.
-/

namespace Selvage.Cil

theorem run_succ (m : Method) (args : List SVal) (n pc : Nat) (stack : List SVal) :
    run m args (n + 1) pc stack = (step m args pc stack).andThen (run m args n) := rfl
theorem andThen_next (pc : Nat) (stack : List SVal) (k : Nat → List SVal → Res) :
    (Step.next pc stack).andThen k = k pc stack := rfl
theorem andThen_done (r : Res) (k : Nat → List SVal → Res) : (Step.done r).andThen k = r := rfl
theorem test_pos {p : Prop} [Decidable p] (h : p) : test p = true := decide_eq_true h
theorem test_neg {p : Prop} [Decidable p] (h : ¬p) : test p = false := decide_eq_false h
theorem checked_true (v : SVal) : checked true v = .ok v := rfl
theorem checked_false (v : SVal) : checked false v = .error .overflow := rfl
theorem flag_true : flag true = .i32 1 := rfl
theorem flag_false : flag false = .i32 0 := rfl

/-- Decides a marked condition from the facts in the context. -/
macro "sel_disch" : tactic => `(tactic| first
  | (simp only [Fits64, Fits32]; omega)
  | (simp only [Fits64, Fits32, not_and_or, Int.not_le, Int.not_lt]; omega)
  | omega)

/-- One instruction: unfold one fuel step at the current pc, evaluate only that step, then hand its
    result to the rest of the run. The instruction is looked up before `exec` is unfolded; otherwise
    the simplifier expands the cases of every instruction and exceeds its step limit. The simplifier works on the step alone (`conv`); letting it rewrite
    the continuation as well makes the kernel check grow exponentially with the fuel (measured:
    fuel 12 took 1.1 s, 16 took 7.4 s, 20 ran out of time), while this form stays below a second. -/
syntax "sel_step" ("[" Lean.Parser.Tactic.simpLemma,* "]")? : tactic
macro_rules
  | `(tactic| sel_step $[[ $extra,* ]]?) => do
    let extra := extra.map (·.getElems) |>.getD #[]
    `(tactic| (
      rw [run_succ]
      conv =>
        lhs; arg 1
        simp only [Cil.step, Cil.fetch, reduceIte, Nat.reduceEqDiff, $extra,*]
        simp (disch := sel_disch) only [Cil.exec, Cil.goto, Cil.binop, Cil.compare, Cil.isZero,
          test_pos, test_neg, checked_true, checked_false, flag_true, flag_false,
          List.map, Val.toSVal, List.getElem?_cons_zero, List.getElem?_cons_succ, List.length_cons, List.length_nil,
          ite_true, ite_false, reduceIte, Bool.false_eq_true,
          Nat.reduceAdd, Nat.reduceLeDiff, Nat.reduceEqDiff,
          BitVec.reduceSignExtend, BitVec.reduceToInt, BitVec.reduceOfInt]
      first
      | rw [andThen_next]
      | rw [andThen_done]))

/-- Runs the method to its end, one instruction at a time. -/
syntax "sel_run" ("[" Lean.Parser.Tactic.simpLemma,* "]")? : tactic
macro_rules
  | `(tactic| sel_run $[[ $extra,* ]]?) => do
    let extra := extra.map (·.getElems) |>.getD #[]
    `(tactic| (repeat (sel_step [$extra,*])); try rfl)

end Selvage.Cil
