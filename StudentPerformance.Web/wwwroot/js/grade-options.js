const student = document.getElementById("StudentId");
const plan = document.getElementById("PlanId");

function filterPlan() {
    const group = student.selectedOptions[0]?.dataset.group;
    for (const option of plan.options) {
        option.disabled = Boolean(option.value && option.dataset.group !== group);
        option.hidden = option.disabled;
    }
    if (plan.selectedOptions[0]?.disabled) plan.value = "";
}

if (student && plan) {
    student.addEventListener("change", filterPlan);
    filterPlan();
}

const kind = document.getElementById("Kind");
const result = document.getElementById("Value");

function filterResults() {
    const scale = kind.value === "credit" ? "credit" : "numeric";
    for (const option of result.options) {
        option.disabled = Boolean(option.dataset.scale && option.dataset.scale !== scale);
        option.hidden = option.disabled;
    }
    if (result.selectedOptions[0]?.disabled) result.value = "";
}

kind.addEventListener("change", filterResults);
filterResults();
